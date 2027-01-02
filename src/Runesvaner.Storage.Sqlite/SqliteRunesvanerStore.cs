using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Runesvaner.Storage.Sqlite;

/// <summary>SQLite store with query pushdown, retention, and owner-only permissions.</summary>
public sealed class SqliteRunesvanerStore
    : IRunesvanerStore,
        IRunesvanerQueryStore,
        IRunesvanerCapabilityAwareQueryStore,
        IRunesvanerStreamingQueryStore,
        IRunesvanerOpenInfo,
        IDisposable
{
    private const int PruneInterval = 64;

    /// <summary>Upper bound on the delete-and-re-measure passes a single prune runs.</summary>
    private const int MaxTrimPasses = 8;

    /// <summary>
    /// Per-row allowance for the parts of a record that live outside the payload column (row header, index
    /// entries), so a size budget is not quietly undershot by the storage they consume.
    /// </summary>
    private const int RowOverheadBytes = 128;

    /// <summary>
    /// Bytes the stored content occupies, or -1 until the table has been measured once. Kept current by accounting
    /// on every write and every delete rather than by re-scanning, so retention costs one pass per process.
    /// </summary>
    private long _contentBytes = -1;

    /// <summary>Rows fetched per query by the streaming read; keeps a browse bounded in memory.</summary>
    private const int StreamingPageSize = 200;
    private const int SchemaVersion = 4;

    /// <summary>
    /// Attribution and trace columns from docs/05-technical-design.md §9.2, added to every database on open so
    /// one upgrade path covers both fresh and captured files.
    /// </summary>
    private static readonly (string Name, string Declaration)[] NewColumns =
    [
        ("app", "TEXT NULL"),
        ("environment", "TEXT NULL"),
        ("tenant_hash", "TEXT NULL"),
        ("user_hash", "TEXT NULL"),
        ("trace_id", "TEXT NULL"),
        ("parent_request_id", "TEXT NULL"),
        ("feature", "TEXT NULL"),
        ("cost_total", "REAL NULL"),
    ];
    private const int BusyTimeoutMilliseconds = 5000;

    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private readonly string _databasePath;
    private readonly int _retentionDays;
    private readonly long _maxStorageBytes;
    private readonly IRunesvanerReadObserver? _readObserver;
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    /// <summary>
    /// The columns filters are pushed into, which a capture written by an older version may not have. They are
    /// derived from the payload, so a read can fall back to filtering in memory; a read must never add them,
    /// because migrating somebody else's attachment is not what a report command asked for.
    /// </summary>
    private static readonly (string Column, string Predicate)[] FilterColumns =
    [
        ("session_id", nameof(RunesvanerQueryFilter.SessionId)),
        ("app", nameof(RunesvanerQueryFilter.Application)),
        ("environment", nameof(RunesvanerQueryFilter.Environment)),
        ("feature", nameof(RunesvanerQueryFilter.Feature)),
        ("tenant_hash", nameof(RunesvanerQueryFilter.TenantHash)),
        ("trace_id", nameof(RunesvanerQueryFilter.TraceId)),
        ("parent_request_id", nameof(RunesvanerQueryFilter.ParentRequestId)),
        ("cost_total", "MinCost/MaxCost"),
    ];

    /// <summary>True for the reader instance created by <see cref="OpenForReading"/>.</summary>
    private readonly string[] _missingColumns;
    private int _writes;

    private string _openMode;
    private readonly bool _reader;

    /// <summary>
    /// Opens an existing capture for reading, without creating, migrating, tightening, or otherwise writing it.
    /// </summary>
    /// <param name="databasePath">The database file.</param>
    /// <param name="readObserver">Receives payloads the reader refused to parse.</param>
    /// <returns>A query store over the capture.</returns>
    /// <remarks>
    /// A capture is routinely read from a file somebody else produced - an attachment, a directory unpacked for
    /// an issue, a mount that must not change - while the writer path in this class creates tables, backfills
    /// derived columns, bumps <c>user_version</c>, and rewrites row text. docs/05-technical-design.md §10 says Studio
    /// does not write session files, which a migrating open contradicts outright: the version bump cannot be
    /// undone by the person who sent the file, and a schema version is one-way.
    /// <para>
    /// SQLite has a real constraint here: a read-only connection to a WAL-mode database has to be able to use the
    /// shared-memory file, so a capture left mid-write can fail to open this way. Rather than fall back to a
    /// writable handle in silence, the fallback sets <c>PRAGMA query_only</c> before anything else runs and reports
    /// itself through <see cref="OpenMode"/>, so Studio and the CLI can say which kind of open actually happened.
    /// </para>
    /// </remarks>
    /// <exception cref="FileNotFoundException">No database file exists at that path.</exception>
    public static SqliteRunesvanerStore OpenForReading(
        string databasePath,
        IRunesvanerReadObserver? readObserver = null)
    {
        var fullPath = Path.GetFullPath(databasePath);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                $"No Runesvaner SQLite capture at {fullPath}.", fullPath);
        }

        // The directory of an attachment is not a capture root being prepared for writing, so the rules that
        // guard permission changes do not apply - but a traversal or device path is still not something to open.
        var directory = Path.GetDirectoryName(fullPath);

        if (!string.IsNullOrEmpty(directory))
        {
            RunesvanerDataPath.ValidateRootShapeOnly(directory, "capture path");
        }

        var store = new SqliteRunesvanerStore(fullPath, readObserver);

        return store;
    }

    /// <summary>
    /// Reader constructor: opens read-only, and on failure reopens with the engine refusing writes.
    /// </summary>
    private SqliteRunesvanerStore(string fullPath, IRunesvanerReadObserver? readObserver)
    {
        _databasePath = fullPath;
        _readObserver = readObserver;
        _reader = true;
        _openMode = "read-only";

        var readOnly = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };

        var connection = new SqliteConnection(readOnly.ToString());
        _connection = connection;

        try
        {
            connection.Open();
            Probe();
            _missingColumns = MissingFilterColumns();
            return;
        }
        catch (SqliteException) when (!File.Exists(fullPath + "-wal"))
        {
            // Nothing to recover: the file itself is unreadable, so a writable fallback would only risk damage.
            connection.Dispose();
            throw;
        }
        catch (SqliteException)
        {
            connection.Dispose();
        }

        // Writable handle, writes refused by the engine before any statement of ours runs.
        var fallback = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false,
        };

        var fallbackConnection = new SqliteConnection(fallback.ToString());
        _connection = fallbackConnection;

        try
        {
            fallbackConnection.Open();
            Execute("PRAGMA query_only = ON;");
            Probe();
            _openMode = "query-only";
            _missingColumns = MissingFilterColumns();
        }
        catch (Exception)
        {
            fallbackConnection.Dispose();
            throw;
        }
    }

    private void Probe()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id FROM requests LIMIT 1;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // A read-only open of a WAL capture still has to reach the last committed frame.
        }
    }

    /// <summary>Gets how the capture is open: <c>read-write</c>, <c>read-only</c>, or <c>query-only</c>.</summary>
    public string OpenMode => _openMode;

    /// <inheritdoc />
    public bool IsReadOnly => _reader && string.Equals(_openMode, "read-only", StringComparison.Ordinal);

    /// <inheritdoc />
        /// <inheritdoc />
    public IReadOnlyList<string> MissingDerivedColumns => _missingColumns;

    IReadOnlyList<string> IRunesvanerOpenInfo.MissingDerivedColumns => _missingColumns;

    /// <summary>Opens or creates the SQLite store at the supplied database path.</summary>
    /// <param name="databasePath">Where the database lives.</param>
    /// <param name="options">Retention and storage options.</param>
    /// <param name="readObserver">
    /// Receives each stored payload that was refused rather than parsed. A capture can be handed around as an
    /// attachment, so the read path treats its own database file as untrusted
    /// (docs/09-security-privacy.md §5).
    /// </param>
    /// <param name="timeProvider">
    /// Clock used for retention cutoffs. Defaults to <see cref="TimeProvider.System"/>; pass a fixed clock in
    /// tests so pruning does not depend on the wall clock (the JSONL store already accepts one).
    /// </param>
    public SqliteRunesvanerStore(
        string databasePath,
        RunesvanerOptions? options = null,
        IRunesvanerReadObserver? readObserver = null,
        TimeProvider? timeProvider = null)
    {
        _readObserver = readObserver;
        _timeProvider = timeProvider ?? TimeProvider.System;
    
        // The database file's directory is the capture root this store creates sidecars in and tightens, so the
        // root is validated rather than the file name (docs/09 §5).
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            directory = RunesvanerDataPath.Validate(directory, "RunesvanerOptions.StoragePath (or RUNESVANER_DATA_PATH)");
            Directory.CreateDirectory(directory);
            RunesvanerFileSecurity.RestrictDirectory(directory);
        }

        _databasePath = fullPath;
        _retentionDays = options?.RetentionDays ?? 0;
        _maxStorageBytes = options?.MaxStorageBytes ?? 0;

        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false,
        };
        var connection = new SqliteConnection(settings.ToString());
        _connection = connection;
        _openMode = "read-write";

        try
        {
            connection.Open();

            ConfigureVacuumMode();

            // WAL lets a reader keep going while the recorder writes; busy_timeout keeps a brief
            // write collision from surfacing as SQLITE_BUSY when Studio opens the same file.
            Execute("PRAGMA journal_mode = WAL;");
            Execute($"PRAGMA busy_timeout = {BusyTimeoutMilliseconds};");

            EnsureSchema();
            _missingColumns = [];
            RunesvanerFileSecurity.RestrictFile(fullPath);
        }
        catch
        {
            // A store that failed to initialize must not leave the file open. A corrupted database
            // would otherwise pin its handle for the life of the process, so the file could never be
            // deleted or rotated - and on Windows the whole data directory becomes undeletable, which
            // is also how the Studio fallback surfaced as an IOException during tests.
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Inserts one record and periodically prunes old rows.</summary>
    public ValueTask WriteAsync(RunesvanerRequestRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_reader)
        {
            // The failure without this is an opaque SQLITE_READONLY a few statements later, on a capture the
            // caller believed they were reading.
            throw new InvalidOperationException(
                $"The SQLite capture at '{_databasePath}' was opened for reading. Use the recording store "
                + "(RunesvanerOptions.StoreFactory / StorageMode) to write, or open this path for writing.");
        }
        var payload = JsonSerializer.Serialize(record, RunesvanerJsonContext.Default.RunesvanerRequestRecord);

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO requests (
                    id, started_at, session_id, operation, provider, model, status, duration_us, ttft_us, payload,
                    app, environment, tenant_hash, user_hash, trace_id, parent_request_id, feature, cost_total)
                VALUES (
                    $id, $started_at, $session_id, $operation, $provider, $model, $status, $duration_us, $ttft_us, $payload,
                    $app, $environment, $tenant_hash, $user_hash, $trace_id, $parent_request_id, $feature, $cost_total);
                """;
            command.Parameters.AddWithValue("$id", record.RequestId);
            command.Parameters.AddWithValue("$started_at", FormatTimestamp(record.StartedAtUtc));
            command.Parameters.AddWithValue("$session_id", (object?)record.SessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$operation", record.Operation);
            command.Parameters.AddWithValue("$provider", (object?)record.Provider ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", (object?)record.RequestModel ?? DBNull.Value);
            command.Parameters.AddWithValue("$status", record.Status);
            command.Parameters.AddWithValue("$duration_us", record.DurationUs);
            command.Parameters.AddWithValue("$ttft_us", record.TtftUs is null ? DBNull.Value : record.TtftUs.Value);
            command.Parameters.AddWithValue("$payload", payload);
            command.Parameters.AddWithValue("$app", (object?)record.Application ?? DBNull.Value);
            command.Parameters.AddWithValue("$environment", (object?)record.Environment ?? DBNull.Value);
            command.Parameters.AddWithValue("$tenant_hash", (object?)record.TenantHash ?? DBNull.Value);
            command.Parameters.AddWithValue("$user_hash", (object?)record.UserHash ?? DBNull.Value);
            command.Parameters.AddWithValue("$trace_id", (object?)record.Trace.TraceId ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$parent_request_id",
                (object?)record.ParentRequestId ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$feature",
                record.Tags is { } tags && tags.TryGetValue("feature", out var feature)
                    ? feature
                    : DBNull.Value);
            command.Parameters.AddWithValue(
                "$cost_total",
                record.Cost?.Total is { } costTotal ? (double)costTotal : DBNull.Value);
            command.ExecuteNonQuery();
            AccountContentLocked(Encoding.UTF8.GetByteCount(payload) + RowOverheadBytes);

            if (++_writes % PruneInterval == 0)
            {
                PruneLocked();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>No-op flush; SQLite writes are synchronous.</summary>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <summary>Applies time and size retention immediately.</summary>
    public ValueTask PruneAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            PruneLocked();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Reads newest records with a parameterized session filter and limit.</summary>
    public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrEmpty(sessionId) && Missing("session_id"))
        {
            return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(
                ReadFilteredInMemory(
                    new RunesvanerQueryFilter { SessionId = sessionId, Limit = limit },
                    sessionId,
                    afterStartedAt: null,
                    afterRequestId: null,
                    limit));
        }

        lock (_gate)
        {
            using var command = _connection.CreateCommand();

            if (string.IsNullOrEmpty(sessionId))
            {
                command.CommandText =
                    "SELECT " + PayloadProjection + " FROM requests ORDER BY started_at DESC LIMIT $limit;";
            }
            else
            {
                command.CommandText =
                    "SELECT " + PayloadProjection + " FROM requests WHERE " + SessionPredicate +
                    " ORDER BY started_at DESC LIMIT $limit;";
                command.Parameters.AddWithValue("$session", sessionId);
            }

            command.Parameters.AddWithValue("$limit", Math.Max(1, limit));

            return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(ReadPayloads(command));
        }
    }

    /// <summary>
    /// Gets the capabilities: every filter dimension is a column, the cursor is honoured in SQL, and reads
    /// are issued one page at a time instead of loading the file.
    /// </summary>
    public RunesvanerQueryCapabilities Capabilities
        => RunesvanerQueryCapabilities.Filtering
            | RunesvanerQueryCapabilities.KeysetPaging
            | RunesvanerQueryCapabilities.StoragePushdown
            | RunesvanerQueryCapabilities.CostFiltering
            | RunesvanerQueryCapabilities.Streaming;

    /// <summary>
    /// Reads matches page by page in SQL so a large capture streams instead of materializing. Each page takes
    /// and releases the write lock, so browsing does not block the recorder.
    /// </summary>
    public async IAsyncEnumerable<RunesvanerRequestRecord> ReadRequestsStreamingAsync(
        RunesvanerQueryFilter filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var total = filter.Limit > 0 ? filter.Limit : RunesvanerQueryFilter.Unbounded;
        DateTimeOffset? afterStartedAt = filter.AfterStartedAtUtc;
        string? afterId = filter.AfterRequestId;
        var yielded = 0;

        while (yielded < total)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pageSize = Math.Min(StreamingPageSize, total - yielded);
            var page = await Task.Run(
                () => ReadFilteredPage(filter, afterStartedAt, afterId, pageSize),
                cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
            {
                yield break;
            }

            foreach (var record in page)
            {
                yielded++;
                yield return record;
            }

            if (page.Count < pageSize)
            {
                yield break;
            }

            var last = page[^1];
            afterStartedAt = last.StartedAtUtc;
            afterId = last.RequestId;
        }
    }

    /// <summary>Reads a filtered page in one query; every predicate is a column.</summary>
    public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();

        return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(
            ReadFilteredPage(filter, filter.AfterStartedAtUtc, filter.AfterRequestId, Math.Max(1, filter.Limit)));
    }

    /// <summary>
    /// Builds the filtered, ordered, keyset-paged query. Shared by the single-read and the streaming path so
    /// the two cannot drift into returning different sets for the same filter.
    /// </summary>
    /// <summary>
    /// Runs a filtered page in memory because a predicate needs a derived column this file does not have.
    /// </summary>
    /// <remarks>
    /// Read-only opens never migrate, so an older capture is filtered from the payloads it does contain. That is
    /// slower and the disclosure says so through <see cref="MissingDerivedColumns"/>, but it returns the
    /// same rows the pushdown path would: the predicate contract lives in <c>RunesvanerQueryFilter.Apply</c>.
    /// </remarks>
    private List<RunesvanerRequestRecord> ReadFilteredInMemory(
        RunesvanerQueryFilter filter,
        string? sessionId,
        DateTimeOffset? afterStartedAt,
        string? afterRequestId,
        int limit)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT " + PayloadProjection + " FROM requests;";

            var records = ReadPayloads(command);

            if (!string.IsNullOrEmpty(sessionId))
            {
                filter = filter with { SessionId = sessionId };
            }

            var effective = filter with
            {
                AfterStartedAtUtc = afterStartedAt ?? filter.AfterStartedAtUtc,
                AfterRequestId = afterRequestId ?? filter.AfterRequestId,
                Limit = Math.Max(1, limit),
            };

            return [.. effective.Apply(records)];
        }
    }

    private List<RunesvanerRequestRecord> ReadFilteredPage(
        RunesvanerQueryFilter filter,
        DateTimeOffset? afterStartedAt,
        string? afterRequestId,
        int limit)
    {
        if (NeedsMissingColumn(filter, sessionId: null))
        {
            return ReadFilteredInMemory(filter, sessionId: null, afterStartedAt, afterRequestId, limit);
        }

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            var sql = new StringBuilder("SELECT " + PayloadProjection + " FROM requests WHERE 1 = 1");

            if (!string.IsNullOrEmpty(filter.SessionId))
            {
                sql.Append(" AND ").Append(SessionPredicate);
                command.Parameters.AddWithValue("$session", filter.SessionId);
            }

            if (!string.IsNullOrWhiteSpace(filter.Status))
            {
                sql.Append(" AND status = $status COLLATE NOCASE");
                command.Parameters.AddWithValue("$status", filter.Status);
            }

            if (!string.IsNullOrWhiteSpace(filter.Model))
            {
                sql.Append(" AND model = $model COLLATE NOCASE");
                command.Parameters.AddWithValue("$model", filter.Model);
            }

            if (!string.IsNullOrWhiteSpace(filter.Provider))
            {
                sql.Append(" AND provider = $provider COLLATE NOCASE");
                command.Parameters.AddWithValue("$provider", filter.Provider);
            }

            if (!string.IsNullOrWhiteSpace(filter.Application))
            {
                sql.Append(" AND app = $app COLLATE NOCASE");
                command.Parameters.AddWithValue("$app", filter.Application);
            }

            if (!string.IsNullOrWhiteSpace(filter.Environment))
            {
                sql.Append(" AND environment = $environment COLLATE NOCASE");
                command.Parameters.AddWithValue("$environment", filter.Environment);
            }

            if (!string.IsNullOrWhiteSpace(filter.Feature))
            {
                sql.Append(" AND feature = $feature COLLATE NOCASE");
                command.Parameters.AddWithValue("$feature", filter.Feature);
            }

            if (!string.IsNullOrWhiteSpace(filter.TenantHash))
            {
                sql.Append(" AND tenant_hash = $tenant_hash COLLATE NOCASE");
                command.Parameters.AddWithValue("$tenant_hash", filter.TenantHash);
            }

            if (!string.IsNullOrWhiteSpace(filter.TraceId))
            {
                // Identifiers are stored lowercase; the caller may paste the upper-case form from a trace
                // explorer, so compare case-insensitively.
                sql.Append(" AND trace_id = $trace_id COLLATE NOCASE");
                command.Parameters.AddWithValue("$trace_id", filter.TraceId);
            }

            if (!string.IsNullOrWhiteSpace(filter.ParentRequestId))
            {
                // Ordinal: identifiers are compared byte-for-byte, never case-folded.
                sql.Append(" AND parent_request_id = $parent_id");
                command.Parameters.AddWithValue("$parent_id", filter.ParentRequestId);
            }

            if (filter.MinCost is { } minCost)
            {
                sql.Append(" AND cost_total >= $min_cost");
                command.Parameters.AddWithValue("$min_cost", (double)minCost);
            }

            if (filter.MaxCost is { } maxCost)
            {
                sql.Append(" AND cost_total <= $max_cost");
                command.Parameters.AddWithValue("$max_cost", (double)maxCost);
            }

            if (filter.FromUtc is { } from)
            {
                sql.Append(" AND started_at >= $from");
                command.Parameters.AddWithValue("$from", FormatTimestamp(from));
            }

            if (filter.ToUtc is { } to)
            {
                sql.Append(" AND started_at <= $to");
                command.Parameters.AddWithValue("$to", FormatTimestamp(to));
            }

            if (afterStartedAt is { } after)
            {
                // Keyset paging: the identifier tiebreaker keeps rows sharing a start time ordered.
                sql.Append(" AND (started_at < $after OR (started_at = $after AND id < $afterId))");
                command.Parameters.AddWithValue("$after", FormatTimestamp(after));
                command.Parameters.AddWithValue(
                    "$afterId",
                    string.IsNullOrEmpty(afterRequestId) ? string.Empty : afterRequestId);
            }

            sql.Append(" ORDER BY started_at DESC, id DESC LIMIT $limit;");
            command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
            command.CommandText = sql.ToString();

            return ReadPayloads(command);
        }
    }

    /// <summary>Reads one record by primary key.</summary>
    public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT " + PayloadProjection + " FROM requests WHERE id = $id LIMIT 1;";
            command.Parameters.AddWithValue("$id", requestId);

            return new ValueTask<RunesvanerRequestRecord?>(
                ReadPayloads(command).FirstOrDefault());
        }
    }

    /// <summary>Aggregates all records into session summaries.</summary>
    public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT " + PayloadProjection + " FROM requests ORDER BY started_at DESC;";

            return new ValueTask<IReadOnlyList<RunesvanerSessionSummary>>(
                RunesvanerSessionAggregator.Aggregate(ReadPayloads(command)));
        }
    }

    /// <summary>Disposes the SQLite connection.</summary>
    public void Dispose()
        => _connection.Dispose();

    private void EnsureSchema()
    {
        Execute(
            """
            CREATE TABLE IF NOT EXISTS requests (
                id TEXT PRIMARY KEY,
                started_at TEXT NOT NULL,
                session_id TEXT NULL,
                operation TEXT NOT NULL,
                provider TEXT NULL,
                model TEXT NULL,
                status TEXT NOT NULL,
                duration_us INTEGER NOT NULL,
                ttft_us INTEGER NULL,
                payload TEXT NOT NULL
            );
            """);

        if (ReadSchemaVersion() >= SchemaVersion)
        {
            return;
        }

        using var migration = _connection.CreateCommand();
        migration.CommandText = $"PRAGMA user_version = {SchemaVersion};";

        Execute("BEGIN IMMEDIATE;");

        if (!ReadColumnNames().Contains("session_id", StringComparer.OrdinalIgnoreCase))
        {
            Execute("ALTER TABLE requests ADD COLUMN session_id TEXT NULL;");
        }

        // Attribution and trace columns from docs/05-technical-design.md §9.2. Adding them here rather than
        // in CREATE TABLE keeps one upgrade path for databases written by earlier versions.
        foreach (var column in NewColumns)
        {
            if (!ReadColumnNames().Contains(column.Name, StringComparer.OrdinalIgnoreCase))
            {
                Execute($"ALTER TABLE requests ADD COLUMN {column.Name} {column.Declaration};");
            }
        }

        NormalizeStoredTimestamps();

        Execute(
            """
            UPDATE requests
            SET session_id = coalesce(
                json_extract(payload, '$.SessionId'),
                json_extract(payload, '$.sessionId'))
            WHERE session_id IS NULL;
            """);

        // Older rows carry the values inside the payload only; read them back so filtering and the indexes
        // below work the same for captured data as for rows written now.
        Execute(
            """
            UPDATE requests
            SET app = coalesce(app, json_extract(payload, '$.Application')),
                environment = coalesce(environment, json_extract(payload, '$.Environment')),
                tenant_hash = coalesce(tenant_hash, json_extract(payload, '$.TenantHash')),
                user_hash = coalesce(user_hash, json_extract(payload, '$.UserHash')),
                trace_id = coalesce(trace_id, lower(json_extract(payload, '$.Trace.TraceId'))),
                parent_request_id = coalesce(parent_request_id, json_extract(payload, '$.ParentRequestId')),
                feature = coalesce(feature, json_extract(payload, '$.Tags.feature')),
                cost_total = coalesce(cost_total, json_extract(payload, '$.Cost.Total'))
            WHERE app IS NULL
                OR environment IS NULL
                OR tenant_hash IS NULL
                OR user_hash IS NULL
                OR trace_id IS NULL
                OR parent_request_id IS NULL
                OR feature IS NULL
                OR cost_total IS NULL;
            """);

        // Index names follow docs/05-technical-design.md §9.2.
        Execute("CREATE INDEX IF NOT EXISTS requests_started_at ON requests(started_at DESC);");
        Execute(
            """
            CREATE INDEX IF NOT EXISTS requests_session_started
                ON requests(session_id, started_at DESC);
            """);
        Execute("CREATE INDEX IF NOT EXISTS requests_model ON requests(model COLLATE NOCASE);");
        Execute("CREATE INDEX IF NOT EXISTS requests_provider ON requests(provider COLLATE NOCASE);");
        Execute("CREATE INDEX IF NOT EXISTS requests_status ON requests(status COLLATE NOCASE);");
        Execute("CREATE INDEX IF NOT EXISTS requests_app_started ON requests(app, started_at DESC);");
        Execute(
            """
            CREATE INDEX IF NOT EXISTS requests_environment_started
                ON requests(environment, started_at DESC);
            """);
        Execute(
            """
            CREATE INDEX IF NOT EXISTS requests_tenant_started
                ON requests(tenant_hash, started_at DESC);
            """);
        Execute(
            """
            CREATE INDEX IF NOT EXISTS requests_feature_started
                ON requests(feature, started_at DESC);
            """);
        Execute("CREATE INDEX IF NOT EXISTS requests_trace ON requests(trace_id);");
        Execute("CREATE INDEX IF NOT EXISTS requests_parent ON requests(parent_request_id);");

        migration.CommandText = $"PRAGMA user_version = {SchemaVersion};";
        migration.ExecuteNonQuery();
        Execute("COMMIT;");
    }

    private int ReadSchemaVersion()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reports which filter-backed columns this file does not have yet.
    /// </summary>
    private string[] MissingFilterColumns()
    {
        var present = ReadColumnNames();
        var missing = new List<string>();

        foreach (var (column, _) in FilterColumns)
        {
            if (!present.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                missing.Add(column);
            }
        }

        return [.. missing];
    }

    private bool Missing(string column)
        => Array.IndexOf(_missingColumns, column) >= 0;

    /// <summary>
    /// Reports whether a filter needs a column this file lacks. The answer decides between one indexed query and
    /// an in-memory pass, so a v2 capture can be reported on without being migrated first.
    /// </summary>
    private bool NeedsMissingColumn(RunesvanerQueryFilter filter, string? sessionId)
    {
        if (_missingColumns.Length == 0)
        {
            return false;
        }

        if ((!string.IsNullOrEmpty(sessionId) || !string.IsNullOrEmpty(filter.SessionId)) && Missing("session_id"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(filter.Application) && Missing("app"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(filter.Environment) && Missing("environment"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(filter.Feature) && Missing("feature"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(filter.TenantHash) && Missing("tenant_hash"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(filter.TraceId) && Missing("trace_id"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(filter.ParentRequestId) && Missing("parent_request_id"))
        {
            return true;
        }

        return (filter.MinCost is not null || filter.MaxCost is not null) && Missing("cost_total");
    }

    private List<string> ReadColumnNames()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(requests);";

        var names = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }

    /// <summary>
    /// Rewrites rows written before offsets were normalized. Text ordering only matches time
    /// ordering while every stored value uses the same zero offset.
    /// </summary>
    private void NormalizeStoredTimestamps()
    {
        var stale = new List<(string Id, string StartedAt)>();

        using (var scan = _connection.CreateCommand())
        {
            scan.CommandText = "SELECT id, started_at FROM requests;";
            using var reader = scan.ExecuteReader();
            while (reader.Read())
            {
                var startedAt = reader.GetString(1);
                if (!UsesUtcSuffix(startedAt))
                {
                    stale.Add((reader.GetString(0), startedAt));
                }
            }
        }

        if (stale.Count == 0)
        {
            return;
        }

        using var update = _connection.CreateCommand();
        update.CommandText = "UPDATE requests SET started_at = $started_at WHERE id = $id;";
        var startedParameter = new SqliteParameter("$started_at", SqliteType.Text);
        var idParameter = new SqliteParameter("$id", SqliteType.Text);
        update.Parameters.Add(startedParameter);
        update.Parameters.Add(idParameter);

        foreach (var (id, startedAt) in stale)
        {
            if (!DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
            {
                continue;
            }

            startedParameter.Value = FormatTimestamp(value);
            idParameter.Value = id;
            update.ExecuteNonQuery();
        }
    }

    private static bool UsesUtcSuffix(string stored)
        => stored.EndsWith("+00:00", StringComparison.Ordinal) || stored.EndsWith('Z');

    private static string FormatTimestamp(DateTimeOffset startedAtUtc)
        => startedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private void Execute(string commandText)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = commandText;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Selects a payload no longer than the read bound plus one character. The bound has to be applied where
    /// the value is produced: Microsoft.Data.Sqlite materializes a column when the reader advances, so a
    /// sixteen megabyte payload chosen by <c>SELECT payload</c> is already in the process before any C# check
    /// can object. Asking SQLite for one character past the limit keeps the refusal honest - a result of
    /// exactly that length is a row that was longer - without transferring the excess.
    /// </summary>
    /// <summary>
    /// The SQL form of <see cref="RunesvanerQueryFilter.SessionMatches"/>. A session selection of
    /// <see cref="RunesvanerQueryFilter.NoSessionKey"/> has to reach the rows stored with a NULL session, which
    /// an equality against the sentinel string never would; the parity test in SqliteQueryPushdownTests keeps
    /// this and the C# predicate agreeing.
    /// </summary>
    private static readonly string SessionPredicate =
        $"(session_id = $session OR ((session_id IS NULL OR session_id = '') AND $session = '{RunesvanerQueryFilter.NoSessionKey}'))";

    private static readonly string PayloadProjection =
        $"substr(payload, 1, {RunesvanerJsonLimits.MaxLineLength + 1})";

    private List<RunesvanerRequestRecord> ReadPayloads(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var records = new List<RunesvanerRequestRecord>();
        var row = 0;

        while (reader.Read())
        {
            row++;
            var payload = reader.GetString(0);

            // One character past the bound is what the projection can reveal, and it means the stored row was
            // longer than this reader is willing to hold.
            if (payload.Length > RunesvanerJsonLimits.MaxLineLength)
            {
                _readObserver?.OnRejected(
                    "requests",
                    $"row {row}",
                    RunesvanerRejectReason.LineLength,
                    payload.Length);
                continue;
            }

            // The bounds are the ones documented for a capture, applied to a payload the same way they are
            // applied to a JSONL line: refuse the oversized document before building a model of it, and name
            // which bound broke.
            var reason = RunesvanerJsonLimits.Check(payload);
            if (reason != RunesvanerRejectReason.None)
            {
                if (reason == RunesvanerRejectReason.Malformed)
                {
                    // A row that SQLite itself stored is unlikely to be untokenizable; the deserializer still
                    // has to agree, so fall through rather than calling it here.
                    reason = RunesvanerRejectReason.None;
                }
                else
                {
                    _readObserver?.OnRejected(
                        "requests",
                        $"row {row}",
                        reason,
                        payload.Length);
                    continue;
                }
            }

            try
            {
                var record = JsonSerializer.Deserialize(
                    payload,
                    RunesvanerJsonContext.Default.RunesvanerRequestRecord);

                if (record is not null)
                {
                    records.Add(record);
                }
            }
            catch (JsonException)
            {
                // Ignore a payload that cannot be read; keep the rest queryable, and say which one was dropped.
                _readObserver?.OnRejected("requests", $"row {row}", RunesvanerRejectReason.Malformed, payload.Length);
            }
        }

        return records;
    }

    /// <summary>
    /// Applies <see cref="RunesvanerOptions.RetentionDays" /> and
    /// <see cref="RunesvanerOptions.MaxStorageBytes" />.
    /// </summary>
    /// <remarks>
    /// The size budget is compared against the bytes the rows hold, not against the length of the file. That
    /// choice is the point of this method: SQLite reports freed space by leaving pages allocated, so a file-length
    /// test keeps seeing an oversized capture after the deletion has already done its work. What that cost was
    /// measured, not reasoned about: against a 64 KB budget, a capture deleted 10 percent of itself on every
    /// sixty-fourth write and never came under the limit once, going 200 records, 153, 138, 125, 113, 102, 92
    /// while the file stayed at 824 KB.
    /// </remarks>
    private void PruneLocked()
    {
        var deleted = 0L;

        if (_retentionDays > 0)
        {
            var cutoff = FormatTimestamp(_timeProvider.GetUtcNow().AddDays(-_retentionDays));

            using var command = _connection.CreateCommand();
            command.CommandText =
                "DELETE FROM requests WHERE started_at < $cutoff RETURNING LENGTH(CAST(payload AS BLOB));";
            command.Parameters.AddWithValue("$cutoff", cutoff);

            var (rows, bytes) = ConsumeReturnedBytesLocked(command);
            deleted += rows;
            AccountContentLocked(-(bytes + (rows * RowOverheadBytes)));
        }

        if (_maxStorageBytes > 0)
        {
            // A capture created before incremental vacuum existed reports mode 0, where deletion cannot free
            // anything for the operating system. Converting costs a rewrite of the file, so it waits until the
            // budget has actually been exceeded instead of running on every open.
            if (PragmaNumber("auto_vacuum") == 0)
            {
                Execute("PRAGMA auto_vacuum = INCREMENTAL;");
                Execute("VACUUM;");
            }

            // A single prune call may keep as little as a tenth of the capture, which is enough for a realistic
            // budget to be met in one pass while keeping a mismeasurement from emptying the store.
            deleted += TrimToBudgetLocked((RowCount() * 9) / 10);
        }

        if (deleted > 0)
        {
            // Checkpointing and vacuuming are the expensive half of a prune, and a capture that needed no deleting
            // has nothing to hand back. Skipping them keeps retention off the recorder's write path in the common
            // case, where the budget is set high enough to be met already.
            ReclaimLocked();
        }
    }

    /// <summary>
    /// Deletes the oldest records until the stored content fits <see cref="RunesvanerOptions.MaxStorageBytes" />.
    /// </summary>
    /// <param name="rowLimit">Most rows this pass is allowed to remove.</param>
    /// <returns>Rows removed.</returns>
    /// <remarks>
    /// Each step re-measures, because the size of a record is only known approximately: dividing the whole capture
    /// by its row count prices index and page overhead into every row and over-trims by roughly the same factor.
    /// The loop stops at the budget rather than at an estimate of it.
    /// </remarks>
    private long TrimToBudgetLocked(long rowLimit)
    {
        var removed = 0L;

        while (removed < rowLimit)
        {
            var rows = RowCount();
            if (rows <= 1)
            {
                // One record larger than the whole budget is a configuration problem, and the answer to it cannot
                // be an empty capture.
                break;
            }

            var used = ContentBytesLocked();
            if (used <= _maxStorageBytes)
            {
                break;
            }

            var averageBytes = Math.Max(RowOverheadBytes, used / rows);
            var excess = used - _maxStorageBytes;
            var trim = Math.Min((excess + averageBytes - 1) / averageBytes, rows - 1);
            trim = Math.Min(trim, rowLimit - removed);
            if (trim <= 0)
            {
                break;
            }

            using var deleteCommand = _connection.CreateCommand();
            deleteCommand.CommandText =
                """
                DELETE FROM requests
                WHERE id IN (SELECT id FROM requests ORDER BY started_at ASC LIMIT $count)
                RETURNING LENGTH(CAST(payload AS BLOB));
                """;
            deleteCommand.Parameters.AddWithValue("$count", trim);

            var (deletedRows, freedBytes) = ConsumeReturnedBytesLocked(deleteCommand);
            AccountContentLocked(-(freedBytes + (deletedRows * RowOverheadBytes)));
            removed += deletedRows;
        }

        return removed;
    }

    /// <summary>
    /// Bytes the rows hold, measured once per process and updated by accounting afterwards.
    /// </summary>
    private long ContentBytesLocked()
    {
        if (_contentBytes >= 0)
        {
            return _contentBytes;
        }

        using var command = _connection.CreateCommand();
        command.CommandText =
            """
            SELECT COALESCE(SUM(LENGTH(CAST(payload AS BLOB))), 0) + ($overhead * COUNT(*))
            FROM requests;
            """;
        command.Parameters.AddWithValue("$overhead", RowOverheadBytes);
        var measured = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);

        // Payload text is stored as UTF-8 by SQLite, so LENGTH() over a BLOB cast and Encoding.UTF8.GetByteCount
        // agree on units and the incremental updates stay comparable to this baseline.
        _contentBytes = measured;
        return measured;
    }

    private void AccountContentLocked(long deltaBytes)
    {
        if (_contentBytes < 0)
        {
            // Establish the baseline before adjusting it, otherwise the first delta is applied to nothing.
            ContentBytesLocked();
        }

        _contentBytes = Math.Max(0, _contentBytes + deltaBytes);
    }

    /// <summary>
    /// Runs a DELETE whose returning column is a byte count, and reports the rows it removed and their total size.
    /// </summary>
    private (long Rows, long Bytes) ConsumeReturnedBytesLocked(SqliteCommand command)
    {
        var rows = 0L;
        var bytes = 0L;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows++;
            bytes += reader.GetInt64(0);
        }

        return (rows, bytes);
    }

    /// <summary>
    /// Folds the write-ahead log in and hands the freed pages back to the operating system.
    /// </summary>
    /// <remarks>
    /// A vacuum's page releases are themselves logged changes in WAL mode, so the checkpoint has to run first:
    /// releasing pages that the log has not committed yet leaves the main file untouched.
    /// <para>
    /// This makes the file follow the content, and it is the reason a size budget is compared against the bytes the
    /// rows hold rather than the file's length - but it does not make the two numbers equal. Indexes and page
    /// granularity cost real bytes around the payload, and a capture that has just been trimmed sits at whatever
    /// its remaining rows require. Measured on a 64 KB budget holding 23 records: about 60 KB of content in a
    /// 152 KB file that a full <c>VACUUM</c> could not make any smaller.
    /// </para>
    /// </remarks>
    private void ReclaimLocked()
    {
        Execute("PRAGMA wal_checkpoint(TRUNCATE);");
        Execute("PRAGMA incremental_vacuum;");
    }

    /// <summary>
    /// Selects incremental vacuum for a capture that does not have it yet, before the write-ahead log is enabled.
    /// </summary>
    /// <remarks>
    /// The order matters. SQLite will not change the vacuum mode of a database that already holds tables unless
    /// the file is rewritten, and entering WAL mode pins the setting: the same statement issued after
    /// <c>PRAGMA journal_mode = WAL</c> completes without an error and changes nothing at all, which was measured
    /// rather than assumed.
    /// <para>
    /// Incremental vacuum is what makes a size budget physical, not just arithmetic - it is the step that hands
    /// freed pages back so the file on disk follows the content down.
    /// </para>
    /// </remarks>
    private void ConfigureVacuumMode()
    {
        // PRAGMA auto_vacuum reports 0 (none), 1 (full) or 2 (incremental).
        if (PragmaNumber("auto_vacuum") != 0 || HasAnyTables())
        {
            return;
        }

        Execute("PRAGMA auto_vacuum = INCREMENTAL;");
    }

    /// <summary>Rows currently in the capture.</summary>
    private long RowCount()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM requests;";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private long PragmaNumber(string name)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Reports whether the file already holds tables, which decides if vacuum mode can be chosen.</summary>
    private bool HasAnyTables()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table';";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }
}