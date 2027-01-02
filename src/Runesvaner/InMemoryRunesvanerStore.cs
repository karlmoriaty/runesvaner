namespace Runesvaner;

/// <summary>Thread-safe in-memory store with query support.</summary>
public sealed class InMemoryRunesvanerStore
    : IRunesvanerStore,
        IRunesvanerQueryStore,
        IRunesvanerCapabilityAwareQueryStore,
        IRunesvanerStreamingQueryStore,
        IRunesvanerOpenInfo
{
    private const int ApproximateRecordBytes = 512;

    private readonly object _gate = new();
    private readonly List<RunesvanerRequestRecord> _records = [];
    private readonly int _retentionDays;
    private readonly long _maxStorageBytes;

    /// <summary>Stores records without a retention limit, as tests and samples do.</summary>
    public InMemoryRunesvanerStore()
    {
    }

    /// <summary>
    /// Stores records while honouring the configured retention window and size budget.
    /// </summary>
    /// <param name="options">Retention settings to enforce, or null to keep every record.</param>
    /// <remarks>
    /// Retention used to be a filesystem concern only: the in-memory store kept whatever it was handed, and
    /// Memory mode never passed options to it. A capture configured with a seven-day window and a size budget was
    /// therefore unbounded for the lifetime of the process, which is the entire capture for the mode most samples
    /// and short-lived services use.
    /// <para>
    /// The size budget is measured in approximate record bytes, since there is no file to stat and the point of
    /// the bound in this mode is heap held by retained records.
    /// </para>
    /// </remarks>
    public InMemoryRunesvanerStore(RunesvanerOptions? options)
    {
        _retentionDays = options?.RetentionDays ?? 0;
        _maxStorageBytes = options?.MaxStorageBytes ?? 0;
    }

    /// <inheritdoc />
    public string OpenMode => "in-memory";

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public IReadOnlyList<string> MissingDerivedColumns => [];

    /// <summary>Stores one request record in memory.</summary>
    public ValueTask WriteAsync(
        RunesvanerRequestRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _records.Add(record);
            PruneLocked();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Applies the configured retention window and size budget to the retained records.</summary>
    private void PruneLocked()
    {
        if (_retentionDays > 0)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays);
            _records.RemoveAll(record => record.StartedAtUtc.ToUniversalTime() < cutoff);
        }

        if (_maxStorageBytes > 0)
        {
            while (_records.Count > 1 && (long)_records.Count * ApproximateRecordBytes > _maxStorageBytes)
            {
                _records.RemoveAt(0);
            }
        }
    }

    /// <summary>Applies the configured retention window and size budget to the retained records.</summary>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>A completed task.</returns>
    public ValueTask PruneAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            PruneLocked();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>No-op flush for the in-memory store.</summary>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <summary>
    /// Gets the capabilities: predicates, cost bounds, and the cursor are honoured in memory, and reads hand
    /// records back one at a time from a snapshot taken under the lock.
    /// </summary>
    public RunesvanerQueryCapabilities Capabilities
        => RunesvanerQueryCapabilities.Filtering
            | RunesvanerQueryCapabilities.KeysetPaging
            | RunesvanerQueryCapabilities.CostFiltering
            | RunesvanerQueryCapabilities.Streaming;

    /// <summary>Reads matches one at a time from a snapshot, so an enumeration cannot mutate mid-flight.</summary>
    public async IAsyncEnumerable<RunesvanerRequestRecord> ReadRequestsStreamingAsync(
        RunesvanerQueryFilter filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        List<RunesvanerRequestRecord> snapshot;

        lock (_gate)
        {
            snapshot = [.. _records];
        }

        foreach (var record in filter.Apply(snapshot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return record;
        }
    }

    /// <summary>Reads the newest records, optionally filtered by session.</summary>
    public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            IEnumerable<RunesvanerRequestRecord> records = _records;

            if (!string.IsNullOrEmpty(sessionId))
            {
                // Shared with the filter and the storage implementations, so the key a session list shows
                // selects the same rows here as it does against SQLite or JSONL - including the bucket for
                // records captured without a session identifier.
                records = records.Where(record =>
                    RunesvanerQueryFilter.SessionMatches(record.SessionId, sessionId));
            }

            return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(
                records
                    .OrderByDescending(record => record.StartedAtUtc)
                    .Take(Math.Max(1, limit))
                    .ToArray());
        }
    }

    /// <summary>Reads one request by identifier.</summary>
    public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return new ValueTask<RunesvanerRequestRecord?>(
                _records.FirstOrDefault(record =>
                    string.Equals(record.RequestId, requestId, StringComparison.Ordinal)));
        }
    }

    /// <summary>Aggregates in-memory records into session summaries.</summary>
    public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return new ValueTask<IReadOnlyList<RunesvanerSessionSummary>>(
                RunesvanerSessionAggregator.Aggregate(_records));
        }
    }
}