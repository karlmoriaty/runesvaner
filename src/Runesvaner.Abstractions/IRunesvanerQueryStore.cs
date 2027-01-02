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

/// <summary>
/// Optional disclosure of how a capture was opened. A tool that reads a file somebody else sent has to be able
/// to say whether it might have changed it, and "we opened it read-only" is only reassuring if the reader can
/// tell that the attempt succeeded rather than quietly taking a writable path instead
/// (docs/05-technical-design.md §10 states Studio does not write session files, and
/// docs/09-security-privacy.md §7 says an untrusted file is opened read-only.)
/// </summary>
public interface IRunesvanerOpenInfo
{
    /// <summary>
    /// Gets how the capture is open: <c>read-only</c>, <c>query-only</c> (writable handle, writes refused by the
    /// engine), or <c>read-write</c>.
    /// </summary>
    string OpenMode { get; }

    /// <summary>Gets whether this connection can modify the capture.</summary>
    bool IsReadOnly { get; }

    /// <summary>
    /// Gets the derived columns the file does not have yet, so filters over them are applied in memory rather
    /// than pushed into SQL.
    /// </summary>
    IReadOnlyList<string> MissingDerivedColumns { get; }
}
