namespace Runesvaner;

/// <summary>Point-in-time counters for the background writer and persistence pipeline.</summary>
public sealed record RunesvanerSelfMonitorSnapshot(
    long Enqueued,
    long Written,
    long Dropped,
    long Failed,
    int QueueLength,
    double AveragePersistMilliseconds);

/// <summary>Thread-safe counters for queueing, persistence, drops, and failures.</summary>
public sealed class RunesvanerSelfMonitor
{
    private long _enqueued;
    private long _written;
    private long _dropped;
    private long _failed;
    private long _persistTicks;
    private long _queueLength;
    private IRunesvanerCollectorObserver? _observer;

    /// <summary>
    /// Gets or sets an observer notified as pipeline events happen, used to publish the collector's own
    /// metrics. Assignment is a single reference write and readers take one snapshot, so a metrics layer can
    /// be attached at composition time without locking the write path.
    /// </summary>
    public IRunesvanerCollectorObserver? Observer
    {
        get => Volatile.Read(ref _observer);
        set => Volatile.Write(ref _observer, value);
    }

    /// <summary>Records that one request was enqueued.</summary>
    public void RecordEnqueued() => Interlocked.Increment(ref _enqueued);

    /// <summary>Records a successful write and its persistence duration.</summary>
    /// <param name="elapsed">Time the store spent persisting the record.</param>
    /// <param name="store">Short name of the store that wrote it, for metric labelling.</param>
    public void RecordWritten(TimeSpan elapsed, string store = "store")
    {
        Interlocked.Increment(ref _written);
        Interlocked.Add(ref _persistTicks, elapsed.Ticks);
        Observer?.OnWriteCompleted(elapsed, store);
    }

    /// <summary>Records a dropped request and why.</summary>
    public void RecordDropped(string reason)
    {
        Interlocked.Increment(ref _dropped);
        Observer?.OnDropped(reason);
    }

    /// <summary>Records a dropped request.</summary>
    public void RecordDropped() => RecordDropped(RunesvanerDropReasons.Shutdown);

    /// <summary>Records several dropped requests at once, for a queue abandoned at shutdown.</summary>
    public void RecordDropped(string reason, int count)
    {
        if (count <= 0)
        {
            return;
        }

        Interlocked.Add(ref _dropped, count);

        // Observers see one event per record so a published counter advances by exactly what the snapshot
        // gained, rather than drifting from it.
        var observer = Observer;
        if (observer is not null)
        {
            for (var i = 0; i < count; i++)
            {
                observer.OnDropped(reason);
            }
        }
    }

    /// <summary>Records a failed write.</summary>
    public void RecordFailed() => Interlocked.Increment(ref _failed);

    /// <summary>Sets the current queue length.</summary>
    public void SetQueueLength(int length) => Interlocked.Exchange(ref _queueLength, length);

    /// <summary>Returns a consistent snapshot of all counters.</summary>
    public RunesvanerSelfMonitorSnapshot Snapshot()
    {
        var written = Interlocked.Read(ref _written);
        var ticks = Interlocked.Read(ref _persistTicks);

        return new RunesvanerSelfMonitorSnapshot(
            Interlocked.Read(ref _enqueued),
            written,
            Interlocked.Read(ref _dropped),
            Interlocked.Read(ref _failed),
            (int)Interlocked.Read(ref _queueLength),
            written == 0 ? 0 : TimeSpan.FromTicks(ticks).TotalMilliseconds / written);
    }
}