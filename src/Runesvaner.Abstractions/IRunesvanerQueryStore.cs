namespace Runesvaner;

/// <summary>Read-only query surface over captured requests.</summary>
public interface IRunesvanerQueryStore
{
    /// <summary>Reads the newest requests, optionally filtered by session.</summary>
    ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the records matching the filter, newest first.</summary>
    /// <remarks>
    /// The default implementation reads through
    /// <see cref="ReadRequestsAsync(string, int, CancellationToken)"/> and applies the remaining
    /// predicates in memory. Stores that keep the filtered fields as columns should override this
    /// method so the whole filter becomes a single query.
    /// </remarks>
    public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return ReadInMemoryAsync(this, filter, cancellationToken);
    }

    private static async ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadInMemoryAsync(
        IRunesvanerQueryStore store,
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken)
    {
        var records = await store
            .ReadRequestsAsync(filter.SessionId, int.MaxValue, cancellationToken)
            .ConfigureAwait(false);

        return filter.Apply(records);
    }

    /// <summary>Reads one request by identifier, or null when it does not exist.</summary>
    ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default);

    /// <summary>Aggregates captured requests into session summaries.</summary>
    ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>Aggregated view of one diagnostic session.</summary>
public sealed record RunesvanerSessionSummary(
    string SessionId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset EndedAtUtc,
    int Requests,
    int Priced,
    int Partial,
    int Unknown,
    decimal TotalCost,
    string[] Models,
    string[] Providers);