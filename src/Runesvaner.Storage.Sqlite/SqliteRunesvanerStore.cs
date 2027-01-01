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
        IDisposable
{
    private const int PruneInterval = 64;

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
    private int _writes;

    /// <summary>Opens or creates the SQLite store at the supplied database path.</summary>
    /// <param name="databasePath">Where the database lives.</param>
    /// <param name="options">Retention and storage options.</param>
    /// <param name="readObserver">
    /// Receives each stored payload that was refused rather than parsed. A capture can be handed around as an
    /// attachment, so the read path treats its own database file as untrusted
    /// (docs/09-security-privacy.md §5).
    /// </param>
    public SqliteRunesvanerStore(
        string databasePath,
        RunesvanerOptions? options = null,
        IRunesvanerReadObserver? readObserver = null)
    {
        _readObserver = readObserver;
    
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

        try
        {
            connection.Open();

            // WAL lets a reader keep going while the recorder writes; busy_timeout keeps a brief
            // write collision from surfacing as SQLITE_BUSY when Studio opens the same file.
            Execute("PRAGMA journal_mode = WAL;");
            Execute($"PRAGMA busy_timeout = {BusyTimeoutMilliseconds};");

            EnsureSchema();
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
    private List<RunesvanerRequestRecord> ReadFilteredPage(
        RunesvanerQueryFilter filter,
        DateTimeOffset? afterStartedAt,
        string? afterRequestId,
        int limit)
    {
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

    private void PruneLocked()
    {
        if (_retentionDays > 0)
        {
            var cutoff = FormatTimestamp(DateTimeOffset.UtcNow.AddDays(-_retentionDays));

            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM requests WHERE started_at < $cutoff;";
            command.Parameters.AddWithValue("$cutoff", cutoff);
            command.ExecuteNonQuery();
        }

        if (_maxStorageBytes <= 0)
        {
            return;
        }

        try
        {
            if (new FileInfo(_databasePath).Length <= _maxStorageBytes)
            {
                return;
            }
        }
        catch (IOException)
        {
            return;
        }

        using var countCommand = _connection.CreateCommand();
        countCommand.CommandText = "SELECT COUNT(*) FROM requests;";
        var total = Convert.ToInt64(countCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        var trim = Math.Max(1, total / 10);

        using var deleteCommand = _connection.CreateCommand();
        deleteCommand.CommandText =
            """
            DELETE FROM requests
            WHERE id IN (SELECT id FROM requests ORDER BY started_at ASC LIMIT $count);
            """;
        deleteCommand.Parameters.AddWithValue("$count", trim);
        deleteCommand.ExecuteNonQuery();
    }
}