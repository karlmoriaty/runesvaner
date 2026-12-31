namespace Runesvaner;

/// <summary>Filter, ordering, and keyset cursor for reading captured requests.</summary>
/// <remarks>
/// Requests are ordered by <see cref="RunesvanerRequestRecord.StartedAtUtc"/> descending with
/// <see cref="RunesvanerRequestRecord.RequestId"/> as a stable tiebreaker. Pass the last returned
/// record's timestamp and identifier back as <see cref="AfterStartedAtUtc"/> and
/// <see cref="AfterRequestId"/> to read the next page without skipping or repeating rows.
/// </remarks>
public sealed record RunesvanerQueryFilter
{
    /// <summary>
    /// A <see cref="Limit"/> value meaning "no cap". Helpers that assemble multiple reads use it because an
    /// ordinary limit means "at most this many records in one read".
    /// </summary>
    public const int Unbounded = int.MaxValue;

    /// <summary>Gets the session to restrict reads to; null or empty reads every session.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the key that selects records captured without a session identifier.
    /// </summary>
    /// <remarks>
    /// Session summaries group those records under one bucket, and the value the UI shows is the value it reads
    /// back, so a row a person clicks has to select the same rows again. A per-record stand-in (the date, for
    /// instance) displays as a session and then queries to nothing, which was the bug this constant exists to
    /// prevent. It cannot collide with a real identifier: session ids are ULID-shaped and this contains spaces.
    /// </remarks>
    public const string NoSessionKey = "(no session)";

    /// <summary>
    /// Decides whether a record's session identifier satisfies a session selection. One method, because the
    /// in-memory filter, the JSONL reader and the SQLite pushdown must agree; SQLite re-expresses it as SQL and
    /// a parity test holds the two together.
    /// </summary>
    /// <param name="storedSessionId">The session identifier on the record, possibly absent.</param>
    /// <param name="requestedSessionId">The session selection, or null for no selection.</param>
    /// <returns>True when the record belongs in the result.</returns>
    public static bool SessionMatches(string? storedSessionId, string? requestedSessionId)
    {
        if (string.IsNullOrEmpty(requestedSessionId))
        {
            return true;
        }

        if (string.Equals(requestedSessionId, NoSessionKey, StringComparison.Ordinal))
        {
            return string.IsNullOrEmpty(storedSessionId);
        }

        return string.Equals(storedSessionId, requestedSessionId, StringComparison.Ordinal);
    }

    /// <summary>Gets the request status to restrict reads to, matched case-insensitively.</summary>
    public string? Status { get; init; }

    /// <summary>Gets the model to restrict reads to, matched case-insensitively.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the provider to restrict reads to, matched case-insensitively.</summary>
    public string? Provider { get; init; }

    /// <summary>Gets the application name the requests were captured under.</summary>
    public string? Application { get; init; }

    /// <summary>Gets the environment name the requests were captured under.</summary>
    public string? Environment { get; init; }

    /// <summary>Gets the <c>feature</c> tag the requests must carry.</summary>
    public string? Feature { get; init; }

    /// <summary>Gets the hashed tenant identifier the requests must belong to.</summary>
    public string? TenantHash { get; init; }

    /// <summary>Gets the W3C trace identifier the requests must belong to.</summary>
    public string? TraceId { get; init; }

    /// <summary>
    /// Gets the agent step the requests must belong to. Combined with a session or time window this reads one
    /// level of an agent tree; a store that ignores it would return the whole capture as if it were the step's
    /// children, which is why stores must declare <see cref="RunesvanerQueryCapabilities.Filtering"/>.
    /// </summary>
    public string? ParentRequestId { get; init; }

    /// <summary>Gets the inclusive lower bound of the recorded total cost.</summary>
    public decimal? MinCost { get; init; }

    /// <summary>Gets the inclusive upper bound of the recorded total cost.</summary>
    public decimal? MaxCost { get; init; }

    /// <summary>Gets the inclusive lower bound of the request start time.</summary>
    public DateTimeOffset? FromUtc { get; init; }

    /// <summary>Gets the inclusive upper bound of the request start time.</summary>
    public DateTimeOffset? ToUtc { get; init; }

    /// <summary>Gets the start time of the last record of the previous page.</summary>
    public DateTimeOffset? AfterStartedAtUtc { get; init; }

    /// <summary>Gets the identifier of the last record of the previous page.</summary>
    public string? AfterRequestId { get; init; }

    /// <summary>
    /// Gets the maximum number of records to return from one read; values below one return one record.
    /// Use <see cref="Unbounded"/> to ask for every match.
    /// </summary>
    public int Limit { get; init; } = 100;

    /// <summary>Applies the filter, ordering, and cursor to records already held in memory.</summary>
    /// <param name="records">The records to narrow. They do not need to be sorted.</param>
    /// <returns>The filtered records, newest first, at most <see cref="Limit"/> of them.</returns>
    public IReadOnlyList<RunesvanerRequestRecord> Apply(IEnumerable<RunesvanerRequestRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        IEnumerable<RunesvanerRequestRecord> selected = records;

        if (!string.IsNullOrEmpty(SessionId))
        {
            selected = selected.Where(record => SessionMatches(record.SessionId, SessionId));
        }

        if (!string.IsNullOrWhiteSpace(Status))
        {
            selected = selected.Where(record =>
                string.Equals(record.Status, Status, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(Model))
        {
            selected = selected.Where(record =>
                string.Equals(record.RequestModel ?? record.ResponseModel, Model, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(Provider))
        {
            selected = selected.Where(record =>
                string.Equals(record.Provider, Provider, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(Application))
        {
            selected = selected.Where(record =>
                string.Equals(record.Application, Application, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(Environment))
        {
            selected = selected.Where(record =>
                string.Equals(record.Environment, Environment, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(Feature))
        {
            selected = selected.Where(record =>
                record.Tags is { } tags
                && tags.TryGetValue("feature", out var feature)
                && string.Equals(feature, Feature, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(TenantHash))
        {
            selected = selected.Where(record =>
                string.Equals(record.TenantHash, TenantHash, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(TraceId))
        {
            selected = selected.Where(record =>
                string.Equals(record.Trace.TraceId, TraceId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(ParentRequestId))
        {
            selected = selected.Where(record =>
                string.Equals(record.ParentRequestId, ParentRequestId, StringComparison.Ordinal));
        }

        if (MinCost is { } minCost)
        {
            selected = selected.Where(record => record.Cost?.Total is { } total && total >= minCost);
        }

        if (MaxCost is { } maxCost)
        {
            selected = selected.Where(record => record.Cost?.Total is { } total && total <= maxCost);
        }

        if (FromUtc is { } from)
        {
            selected = selected.Where(record => record.StartedAtUtc >= from);
        }

        if (ToUtc is { } to)
        {
            selected = selected.Where(record => record.StartedAtUtc <= to);
        }

        if (AfterStartedAtUtc is { } after)
        {
            selected = string.IsNullOrEmpty(AfterRequestId)
                ? selected.Where(record => record.StartedAtUtc < after)
                : selected.Where(record => record.StartedAtUtc < after ||
                    (record.StartedAtUtc == after &&
                     string.CompareOrdinal(record.RequestId, AfterRequestId) < 0));
        }

        return selected
            .OrderByDescending(record => record.StartedAtUtc)
            .ThenByDescending(record => record.RequestId, StringComparer.Ordinal)
            .Take(Math.Max(1, Limit))
            .ToArray();
    }
}
