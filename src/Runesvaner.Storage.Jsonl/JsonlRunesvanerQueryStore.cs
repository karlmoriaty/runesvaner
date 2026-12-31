namespace Runesvaner.Storage.Jsonl;

/// <summary>Read-only queries over JSON Lines session files.</summary>
public sealed class JsonlRunesvanerQueryStore
    : IRunesvanerQueryStore,
        IRunesvanerCapabilityAwareQueryStore,
        IRunesvanerStreamingQueryStore
{
    private readonly string _directory;

    /// <summary>Creates a query store over the supplied data directory.</summary>
    public JsonlRunesvanerQueryStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    /// <summary>
    /// Gets the capabilities. Predicates, cost bounds, and the cursor are honoured, but ordering across daily
    /// files requires buffering in this process rather than pushing into storage.
    /// </summary>
    public RunesvanerQueryCapabilities Capabilities
        => RunesvanerQueryCapabilities.Filtering
            | RunesvanerQueryCapabilities.KeysetPaging
            | RunesvanerQueryCapabilities.CostFiltering
            | RunesvanerQueryCapabilities.Streaming;

    /// <summary>
    /// Enumerates matches, yielding as it goes. Newest-first ordering means the files are collected before the
    /// first record is returned; what streaming buys here is that the caller never assembles its own pages and
    /// that records leave one at a time.
    /// </summary>
    public async IAsyncEnumerable<RunesvanerRequestRecord> ReadRequestsStreamingAsync(
        RunesvanerQueryFilter filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var matches = filter.Apply(JsonlRunesvanerStore.ReadAll(_directory));

        foreach (var record in matches)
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
        var records = JsonlRunesvanerStore.ReadAll(_directory);

        if (!string.IsNullOrEmpty(sessionId))
        {
            records = records.Where(record =>
                string.Equals(record.SessionId, sessionId, StringComparison.Ordinal));
        }

        return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(
            records
                .OrderByDescending(record => record.StartedAtUtc)
                .Take(Math.Max(1, limit))
                .ToArray());
    }

    /// <summary>Reads one request by identifier.</summary>
    public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var record = JsonlRunesvanerStore.ReadAll(_directory)
            .FirstOrDefault(candidate =>
                string.Equals(candidate.RequestId, requestId, StringComparison.Ordinal));

        return new ValueTask<RunesvanerRequestRecord?>(record);
    }

    /// <summary>Aggregates records into session summaries.</summary>
    public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<IReadOnlyList<RunesvanerSessionSummary>>(
            RunesvanerSessionAggregator.Aggregate(JsonlRunesvanerStore.ReadAll(_directory)));
    }
}