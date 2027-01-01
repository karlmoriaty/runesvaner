namespace Runesvaner;

/// <summary>Thread-safe in-memory store with query support.</summary>
public sealed class InMemoryRunesvanerStore
    : IRunesvanerStore,
        IRunesvanerQueryStore,
        IRunesvanerCapabilityAwareQueryStore,
        IRunesvanerStreamingQueryStore,
        IRunesvanerOpenInfo
{
    private readonly object _gate = new();
    private readonly List<RunesvanerRequestRecord> _records = new();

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