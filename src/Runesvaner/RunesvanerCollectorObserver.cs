namespace Runesvaner;

/// <summary>
/// Hook for publishing the behavior of the collection pipeline itself. The pipeline swallows failures so it
/// never disturbs the business request, which leaves counters as the only way an operator learns records are
/// being lost; this interface lets a metrics layer observe the same events where they happen instead of
/// polling a snapshot and guessing at deltas (docs/06-observability-model.md §9).
/// </summary>
public interface IRunesvanerCollectorObserver
{
    /// <summary>Records that one request was discarded before or during persistence.</summary>
    /// <param name="reason">
    /// Machine-readable reason: <c>queue_full</c>, <c>degraded</c>, <c>shutdown</c>, or <c>write_failed</c>.</param>
    void OnDropped(string reason);

    /// <summary>Records how long one record took to reach storage.</summary>
    /// <param name="elapsed">Time spent persisting the record.</param>
    /// <param name="store">Short name of the store that performed the write.</param>
    void OnWriteCompleted(TimeSpan elapsed, string store);
}

/// <summary>Reasons the collector reports for a discarded record.</summary>
public static class RunesvanerDropReasons
{
    /// <summary>The bounded queue was full and the oldest record was evicted.</summary>
    public const string QueueFull = "queue_full";

    /// <summary>
    /// Persistence was failing, the writer degraded to an in-memory buffer, and that buffer was full, so the
    /// oldest parked record was evicted. Distinct from <see cref="QueueFull"/>: an ordinary queue overflow
    /// happens while storage is healthy, this one only while the circuit breaker is open.
    /// </summary>
    public const string Degraded = "degraded";

    /// <summary>The pipeline shut down before the record could be written.</summary>
    public const string Shutdown = "shutdown";

    /// <summary>The store rejected the write.</summary>
    public const string WriteFailed = "write_failed";
}
