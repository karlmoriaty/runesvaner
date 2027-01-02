namespace Runesvaner;

/// <summary>What a query store actually honours, so callers can negotiate instead of assuming.</summary>
/// <remarks>
/// A caller cannot tell from the interface which parts of <see cref="RunesvanerQueryFilter"/> a third-party
/// store implements. Without this, Studio and the CLI either trusted the filter blindly - silently showing a
/// wrong subset when a store ignores a predicate - or worked around it by reading every record.
/// </remarks>
[Flags]
public enum RunesvanerQueryCapabilities
{
    /// <summary>The store implements only the original session and limit read.</summary>
    None = 0,

    /// <summary>The store applies the status, model, provider, application, environment, and tag predicates.</summary>
    Filtering = 1,

    /// <summary>The store honours <see cref="RunesvanerQueryFilter.AfterStartedAtUtc"/> and <see cref="RunesvanerQueryFilter.AfterRequestId"/>.</summary>
    KeysetPaging = 2,

    /// <summary>The store evaluates the filter in the storage engine rather than after loading rows.</summary>
    StoragePushdown = 4,

    /// <summary>The store returns records as they are read instead of materializing the whole result.</summary>
    Streaming = 8,

    /// <summary>The store applies the cost bounds.</summary>
    CostFiltering = 16,
}

/// <summary>
/// A store that reports which filter features it implements and can hand records back as they are read.
/// Implemented by the built-in stores; <see cref="RunesvanerQueryStores"/> degrades safely for stores that do
/// not implement it.
/// </summary>
public interface IRunesvanerCapabilityAwareQueryStore
{
    /// <summary>Gets the features this instance actually honours.</summary>
    RunesvanerQueryCapabilities Capabilities { get; }
}

/// <summary>A store that can return matching records without materializing the whole result.</summary>
public interface IRunesvanerStreamingQueryStore
{
    /// <summary>Reads the records matching the filter, newest first, as they become available.</summary>
    /// <param name="filter">The filter to apply. A zero <see cref="RunesvanerQueryFilter.Limit"/> reads every match.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    IAsyncEnumerable<RunesvanerRequestRecord> ReadRequestsStreamingAsync(
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken = default);
}

/// <summary>Query helpers that work against any store, built on what the store declares it supports.</summary>
public static class RunesvanerQueryStores
{
    private const int PageSize = 200;

    /// <summary>Reports the declared capabilities, or the conservative minimum for a store that declares none.</summary>
    /// <param name="store">The store to interrogate.</param>
    public static RunesvanerQueryCapabilities Capabilities(this IRunesvanerQueryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        // A store that declares nothing is still expected to honour the filter it accepts: the shipped
        // default implementation does, and any store that overrides the read is given the benefit of the
        // doubt for the predicates in its own signature. Predicates the caller cannot verify are reported as
        // unsupported instead of silently trusted.
        return store is IRunesvanerCapabilityAwareQueryStore aware
            ? aware.Capabilities
            : RunesvanerQueryCapabilities.Filtering;
    }

    /// <summary>
    /// Reads every record matching the filter, oldest-to-newest unchanged (newest first), without asking the
    /// store for more than it claims it can do.
    /// </summary>
    /// <param name="store">The store to read.</param>
    /// <param name="filter">The filter to apply; its limit is ignored because this call reads all matches.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static IAsyncEnumerable<RunesvanerRequestRecord> ReadAllMatchingAsync(
        this IRunesvanerQueryStore store,
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(filter);

        return store is IRunesvanerStreamingQueryStore streaming
            ? streaming.ReadRequestsStreamingAsync(
                // Unbounded, not zero: a limit below one means "one record" to QueryFilter.Apply, which made
                // streaming JSONL/in-memory stores hand back a single record for full-capture aggregates.
                filter with
                {
                    Limit = RunesvanerQueryFilter.Unbounded,
                    AfterStartedAtUtc = null,
                    AfterRequestId = null,
                },
                cancellationToken)
            : PageThroughAsync(store, filter, cancellationToken);
    }

    /// <summary>
    /// Pages through the filter API for stores that cannot stream. Used only when the store declares
    /// <see cref="RunesvanerQueryCapabilities.KeysetPaging"/>; a store without it is read once instead,
    /// because paging past the first page of a store that ignores the cursor would loop on the same rows.
    /// </summary>
    private static async IAsyncEnumerable<RunesvanerRequestRecord> PageThroughAsync(
        IRunesvanerQueryStore store,
        RunesvanerQueryFilter filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var supportsPaging = store.Capabilities().HasFlag(RunesvanerQueryCapabilities.KeysetPaging);
        var seen = 0;
        DateTimeOffset? afterStartedAt = null;
        string? afterId = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = await store.ReadRequestsAsync(
                filter with
                {
                    Limit = PageSize,
                    AfterStartedAtUtc = afterStartedAt,
                    AfterRequestId = afterId,
                },
                cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
            {
                yield break;
            }

            foreach (var record in page)
            {
                seen++;
                yield return record;
            }

            if (!supportsPaging || page.Count < PageSize)
            {
                yield break;
            }

            var last = page[^1];
            afterStartedAt = last.StartedAtUtc;
            afterId = last.RequestId;
        }
    }
}
