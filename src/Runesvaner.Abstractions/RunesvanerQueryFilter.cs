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
    /// <summary>Gets the session to restrict reads to; null or empty reads every session.</summary>
    public string? SessionId { get; init; }

    /// <summary>Gets the request status to restrict reads to, matched case-insensitively.</summary>
    public string? Status { get; init; }

    /// <summary>Gets the model to restrict reads to, matched case-insensitively.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the provider to restrict reads to, matched case-insensitively.</summary>
    public string? Provider { get; init; }

    /// <summary>Gets the inclusive lower bound of the request start time.</summary>
    public DateTimeOffset? FromUtc { get; init; }

    /// <summary>Gets the inclusive upper bound of the request start time.</summary>
    public DateTimeOffset? ToUtc { get; init; }

    /// <summary>Gets the start time of the last record of the previous page.</summary>
    public DateTimeOffset? AfterStartedAtUtc { get; init; }

    /// <summary>Gets the identifier of the last record of the previous page.</summary>
    public string? AfterRequestId { get; init; }

    /// <summary>Gets the maximum number of records to return; values below one return one record.</summary>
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
            selected = selected.Where(record =>
                string.Equals(record.SessionId, SessionId, StringComparison.Ordinal));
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
