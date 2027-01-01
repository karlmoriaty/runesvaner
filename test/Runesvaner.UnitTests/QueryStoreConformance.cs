using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// A single query-store backend, described by what it can do rather than by what it is. The point of the suite is
/// that a third-party <see cref="IRunesvanerQueryStore"/> becomes a test target by supplying one of these, so the
/// built-in stores carry no privilege in the assertions.
/// </summary>
internal sealed record QueryStoreBackend
{
    /// <summary>Gets the name used in assertion messages.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets a factory that seeds the supplied records and returns the store under test. Asynchronous because
    /// writing is what every real store exposes, and a test harness that blocks on it would be a dead end the
    /// moment someone runs it under a synchronization context.
    /// </summary>
    public required Func<IReadOnlyList<RunesvanerRequestRecord>, Task<IDisposableStore>> OpenAsync { get; init; }

    /// <summary>
    /// Gets a factory that opens an existing location again, without seeding it. Required when
    /// <see cref="Persists" /> is true: "the capture is still there after closing" is only a meaningful claim if
    /// the second open points at the same place, and a factory that mints a fresh location would make the check
    /// pass vacuously or fail for the wrong reason.
    /// </summary>
    public Func<string, Task<IDisposableStore>>? ReopenAsync { get; init; }

    /// <summary>
    /// Gets whether records survive dispose-and-reopen. False for a store whose lifetime is the object's, which
    /// is a legitimate implementation rather than a defect - the assertion is skipped, never guessed at.
    /// </summary>
    public bool Persists { get; init; }

    /// <summary>Gets whether the backend is a file the tool might be asked to open read-only.</summary>
    public bool FileBacked { get; init; }
}

/// <summary>A store together with the means to close it.</summary>
internal sealed class IDisposableStore : IAsyncDisposable
{
    private readonly IDisposable? _owner;

    private IDisposableStore(IRunesvanerQueryStore store, IDisposable? owner, string? path, string? location)
    {
        Store = store;
        _owner = owner;
        Path = path;
        Location = location ?? path;
    }

    /// <summary>Creates a disposable wrapper over the store under test.</summary>
    /// <param name="store">The query surface.</param>
    /// <param name="owner">The object to dispose, when it is not the store itself.</param>
    /// <param name="path">The backing file, for the checks that need one.</param>
    /// <returns>The wrapper.</returns>
    public static IDisposableStore Create(
        IRunesvanerQueryStore store,
        IDisposable? owner = null,
        string? path = null,
        string? location = null)
        => new(store, owner, path, location);

    /// <summary>Gets the query surface under test.</summary>
    public IRunesvanerQueryStore Store { get; }

    /// <summary>Gets the file behind the store, when it has one.</summary>
    public string? Path { get; }

    /// <summary>
    /// Gets the thing a tool is pointed at to read this capture again. For a single-file backend that is the file
    /// itself; for a directory layout it is the capture root, which is not the same path and got both mixed up the
    /// first time this suite tried to reopen one.
    /// </summary>
    public string? Location { get; }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        (_owner ?? Store as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A store that keeps the mandatory members and nothing else, which is exactly the shape an outside
/// implementation compiles to. It is in the suite because defaults are contractual: the filtered read arrives as a
/// default interface member (docs/07), so a backend that only implements the original three members still has to
/// resolve predicates the same way, and it must not claim capabilities it never implemented.
/// </summary>
internal sealed class MinimalExternalQueryStore : IRunesvanerQueryStore
{
    private readonly List<RunesvanerRequestRecord> _records = [];

    public MinimalExternalQueryStore(IEnumerable<RunesvanerRequestRecord> records)
    {
        _records.AddRange(records);
    }

    public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var records = string.IsNullOrEmpty(sessionId)
            ? _records
            : [.. _records.Where(record => RunesvanerQueryFilter.SessionMatches(record.SessionId, sessionId))];

        return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(
            records
                .OrderByDescending(record => record.StartedAtUtc)
                .ThenByDescending(record => record.RequestId, StringComparer.Ordinal)
                .Take(Math.Max(1, limit))
                .ToArray());
    }

    public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default)
        => new(_records.FirstOrDefault(record =>
            string.Equals(record.RequestId, requestId, StringComparison.Ordinal)));

    public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
        CancellationToken cancellationToken = default)
        => new(RunesvanerSessionAggregator.Aggregate(_records));
}

/// <summary>
/// The shared data set. Every field that some backend filters on takes at least two distinct values, one
/// case variant, and an absent value, because the failures this suite exists to catch are the ones where a store
/// quietly reads a predicate differently than the documented contract does.
/// </summary>
internal static class QueryStoreCorpus
{
    /// <summary>A start time shared by two records, to pin the identifier tiebreaker.</summary>
    internal static readonly DateTimeOffset Anchor = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Builds the corpus once per test; backends receive a copy they may write into.</summary>
    internal static RunesvanerRequestRecord[] Build() =>
    [
        Row("r-01", "session-a", "Ok", "model-one", "provider-a", "checkout", "prod", "summary",
            "tenant-1", "01TRACEALPHA", parent: null, cost: 1.25m, offsetMinutes: 0),
        Row("r-02", "session-a", "Error", "model-two", "provider-b", "checkout", "dev", "summary",
            "tenant-2", "01TRACEBETA", parent: null, cost: 0.5m, offsetMinutes: 1),
        Row("r-03", "session-b", "Ok", "model-one", "provider-a", "search", "prod", "rerank",
            "tenant-1", "01TRACEGAMMA", parent: "r-01", cost: null, offsetMinutes: 2),
        // Same start time as r-04, adjacent identifiers: ordering by identifier is the only thing that separates
        // these two, and a cursor that ignores the tiebreaker would repeat or lose one.
        Row("r-04", "session-b", "Ok", "model-three", "provider-c", "search", "prod", "index",
            "tenant-3", "01TRACED", parent: "r-01", cost: 2.0m, offsetMinutes: 3),
        Row("r-05", "session-b", "Ok", "model-three", "provider-c", "search", "prod", "index",
            "tenant-3", "01TRACEE", parent: "r-01", cost: 3.0m, offsetMinutes: 3),
        Row("r-06", null, "Ok", "model-one", "provider-a", "background", "prod", null,
            null, null, parent: null, cost: 0.05m, offsetMinutes: 4),
        Row("r-07", string.Empty, "Cancelled", "model-two", "provider-b", "background", "stage", null,
            null, null, parent: "r-06", cost: null, offsetMinutes: 5),
        Row("r-08", "session-c", "Timeout", "model-four", "provider-d", "reports", "prod", "digest",
            "tenant-1", null, parent: null, cost: 9.75m, offsetMinutes: 6),
    ];

    private static RunesvanerRequestRecord Row(
        string id,
        string? sessionId,
        string status,
        string model,
        string provider,
        string? application,
        string? environment,
        string? feature,
        string? tenantHash,
        string? traceId,
        string? parent,
        decimal? cost,
        int offsetMinutes)
    {
        Dictionary<string, string>? tags = feature is null
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal) { ["feature"] = feature };

        return new RunesvanerRequestRecord(
            "runesvaner.request.v1",
            id,
            "Chat",
            provider,
            model,
            null,
            Anchor.AddMinutes(offsetMinutes),
            1_000 + offsetMinutes,
            null,
            status,
            new RunesvanerUsage(100, 10, null, null, UsageSource.Provider),
            [],
            tags,
            cost is null
                ? null
                : new CostBreakdown("USD", cost.Value, 0m, 0m, null, cost.Value, CostStatus.Known, "v1"),
            null,
            sessionId,
            null,
            1,
            false,
            1,
            application,
            environment,
            tenantHash,
            "user-hash-1",
            traceId is null ? default : new RunesvanerTraceContext(traceId, null, null),
            parent);
    }
}
