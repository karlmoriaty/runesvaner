using System.Diagnostics.CodeAnalysis;

namespace Runesvaner;

/// <summary>Bounded background writer that isolates business threads from persistence.</summary>
public sealed class RunesvanerBackgroundStore : IRunesvanerStore, IDisposable
{
    private const int FailureThreshold = 5;
    private static readonly TimeSpan DegradeDuration = TimeSpan.FromSeconds(30);


    private readonly IRunesvanerStore _inner;
    private readonly RunesvanerSelfMonitor _monitor;
    private readonly TimeProvider _timeProvider;
    private readonly string _storeName;
    private readonly TimeSpan _drainBudget;
    private readonly int _capacity;
    private readonly Queue<RunesvanerRequestRecord> _queue = new();
    private readonly LinkedList<RunesvanerRequestRecord> _degraded = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private int _outstanding;
    private int _consecutiveFailures;
    private long _degradedUntilTicks;
    private int _disposed;

    /// <summary>Wraps an inner store with a bounded queue and a background pump.</summary>
    public RunesvanerBackgroundStore(
        IRunesvanerStore inner,
        RunesvanerOptions? options = null,
        RunesvanerSelfMonitor? monitor = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        _inner = inner;

        // Metric label for the store behind the writer; the wrapper adds nothing meaningful to the name.
        _storeName = inner.GetType().Name
            .Replace("Runesvaner", string.Empty, StringComparison.Ordinal)
            .Replace("Store", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        // Counters belong to the instance by default so a composed pipeline can decide what is shared, and
        // isolated stores cannot read each other's numbers.
        _monitor = monitor ?? new RunesvanerSelfMonitor();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _capacity = Math.Clamp(options?.BackgroundQueueCapacity ?? 4_096, 1, 1_000_000);
        _drainBudget = options?.BackgroundDrainTimeout ?? TimeSpan.FromSeconds(5);
        if (_drainBudget <= TimeSpan.Zero)
        {
            _drainBudget = TimeSpan.FromSeconds(5);
        }
        _pump = Task.Run(() => PumpAsync(_stop.Token));
    }

    /// <summary>Gets the counters for queueing, persistence, drops, and failures.</summary>
    public RunesvanerSelfMonitor Monitor => _monitor;

    /// <summary>Enqueues a record without blocking on storage I/O.</summary>
    public ValueTask WriteAsync(
        RunesvanerRequestRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            lock (_gate)
            {
                // Checked inside the lock: Dispose marks shutdown under the same lock, so a record cannot
                // slip into a queue whose pump has already stopped.
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _monitor.RecordDropped(RunesvanerDropReasons.Shutdown);
                    return ValueTask.CompletedTask;
                }

                if (_queue.Count >= _capacity)
                {
                    _queue.Dequeue();
                    _monitor.RecordDropped(RunesvanerDropReasons.QueueFull);
                }

                _queue.Enqueue(record);
                _monitor.SetQueueLength(_queue.Count);
                _monitor.RecordEnqueued();
            }

            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Concurrent shutdown: the record left the caller safely but will never be persisted.
            _monitor.RecordDropped(RunesvanerDropReasons.Shutdown);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Waits for the queue to drain and flushes the inner store.</summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_stop.IsCancellationRequested)
            {
                break;
            }

            int pending;
            bool buffered;
            lock (_gate)
            {
                // A record counted as in flight has left the queue or the degraded buffer but not the storage
                // stack, so every counter has to reach zero before a flush may claim the data is durable.
                pending = _queue.Count + Volatile.Read(ref _outstanding);
                buffered = _degraded.Count > 0;
            }

            if (buffered)
            {
                // Work parked while the circuit breaker was open can only leave once the window closes. Wake
                // the pump while we wait, so recovery does not depend on another request arriving.
                if (!IsDegraded())
                {
                    try
                    {
                        _signal.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                pending = Math.Max(pending, 1);
            }

            if (pending == 0)
            {
                break;
            }

            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }

        await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Flushes pending work, stops the pump, and releases resources.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _disposed = 1;
        }

        _stop.Cancel();

        bool pumpFinished;

        try
        {
            // The pump is not cancelled mid-write, so a record that reached storage can still finish.
            pumpFinished = _pump.Wait(_drainBudget);
        }
        catch (AggregateException)
        {
            pumpFinished = true;
        }

        if (!pumpFinished)
        {
            // The pump is stuck on a store that will not answer before shutdown ends. Count what it holds as
            // dropped: over-counting a write that lands later is far worse than losing records in silence.
            _monitor.RecordDropped(RunesvanerDropReasons.Shutdown, Volatile.Read(ref _outstanding));
        }

        DrainRemaining();

        try
        {
            _inner.FlushAsync().AsTask().Wait(_drainBudget);
        }
        catch (Exception)
        {
            _monitor.RecordFailed();
        }

        _signal.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    /// Writes what the stopped pump left behind instead of discarding it, and counts everything that could
    /// not be written as dropped. Without this step a shutdown loses records in silence.
    /// </summary>
    private void DrainRemaining()
    {
        List<RunesvanerRequestRecord> remaining;

        lock (_gate)
        {
            // Degraded-buffer records are older than anything still waiting in the queue: write them first
            // so shutdown preserves the same order a recovery drain would have produced.
            remaining = [.. _degraded, .. _queue];
            _degraded.Clear();
            _queue.Clear();
            _monitor.SetQueueLength(0);
        }

        var started = _timeProvider.GetTimestamp();

        for (var i = 0; i < remaining.Count; i++)
        {
            if (_timeProvider.GetElapsedTime(started, _timeProvider.GetTimestamp()) >= _drainBudget)
            {
                // The drain is time-boxed so a hung disk cannot hang process shutdown. Whatever is left is
                // counted as dropped rather than left unaccounted for.
                _monitor.RecordDropped(RunesvanerDropReasons.Shutdown, remaining.Count - i);
                return;
            }

            var writeStarted = _timeProvider.GetTimestamp();

            try
            {
                if (!_inner.WriteAsync(remaining[i]).AsTask().Wait(_drainBudget))
                {
                    // Waiting with a budget reports a timeout as a false result, which must not be read as a
                    // completed write.
                    _monitor.RecordDropped(RunesvanerDropReasons.Shutdown, remaining.Count - i);
                    return;
                }

                _monitor.RecordWritten(
                    _timeProvider.GetElapsedTime(writeStarted, _timeProvider.GetTimestamp()), _storeName);
            }
            catch (Exception)
            {
                _monitor.RecordFailed();
            }
        }
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                var wakeDelay = DegradedWakeDelay();

                if (wakeDelay is null)
                {
                    await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (wakeDelay.Value > TimeSpan.Zero)
                {
                    // Bounded wait: if the circuit-breaker window closes while work is parked, wake up and
                    // drain it even when no new request arrives. A signal still wakes us immediately.
                    await _signal.WaitAsync(wakeDelay.Value, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                // Dispose released the semaphore while this wait was pending, which means shutdown.
                break;
            }

            if (!IsDegraded())
            {
                await DrainDegradedBufferAsync().ConfigureAwait(false);
            }

            if (!TryDequeue(out var record))
            {
                continue;
            }

            try
            {
                if (IsDegraded())
                {
                    BufferDegraded(record);
                    continue;
                }

                await TryWriteAsync(record).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _outstanding);
            }
        }
    }

    /// <summary>
    /// Wait bound for the pump while the degraded buffer holds work: null when there is nothing parked, zero
    /// once the window has closed, or the time left in the window. Without this the buffer would wait for the
    /// next request to arrive before it could drain.
    /// </summary>
    private TimeSpan? DegradedWakeDelay()
    {
        lock (_gate)
        {
            if (_degraded.Count == 0)
            {
                return null;
            }
        }

        var until = Interlocked.Read(ref _degradedUntilTicks);
        if (until == 0)
        {
            return TimeSpan.Zero;
        }

        var remaining = TimeSpan.FromTicks(until - _timeProvider.GetUtcNow().Ticks);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Parks one record while the circuit breaker is open. The buffer shares the queue's configured capacity,
    /// so a long outage cannot grow memory without bound; overflowing it drops the oldest parked record with
    /// the distinct <c>degraded</c> reason rather than mislabelling it as an ordinary queue overflow.
    /// </summary>
    private void BufferDegraded(RunesvanerRequestRecord record)
    {
        lock (_gate)
        {
            if (_degraded.Count >= _capacity)
            {
                _degraded.RemoveFirst();
                _monitor.RecordDropped(RunesvanerDropReasons.Degraded);
            }

            _degraded.AddLast(record);
        }
    }

    /// <summary>
    /// Writes parked records in arrival order once the window has closed. A failed write leaves the record at
    /// the head of the buffer for a later attempt; the pump only returns to waiting, so a persistently failing
    /// store cannot spin here.
    /// </summary>
    private async Task DrainDegradedBufferAsync()
    {
        while (!IsDegraded())
        {
            RunesvanerRequestRecord next;

            lock (_gate)
            {
                if (_degraded.First is null)
                {
                    return;
                }

                next = _degraded.First.Value;
                _degraded.RemoveFirst();
                Interlocked.Increment(ref _outstanding);
            }

            bool written;

            try
            {
                written = await TryWriteAsync(next).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _outstanding);
            }

            if (!written)
            {
                lock (_gate)
                {
                    _degraded.AddFirst(next);
                }

                return;
            }
        }
    }

    /// <summary>Writes one record once, updating the circuit breaker and counters on either outcome.</summary>
    private async Task<bool> TryWriteAsync(RunesvanerRequestRecord record)
    {
        var started = _timeProvider.GetTimestamp();

        try
        {
            // Deliberately CancellationToken.None: cancelling the pump used to cancel writes that had
            // already reached storage, turning an orderly shutdown into lost records.
            await _inner.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
            _monitor.RecordWritten(
                _timeProvider.GetElapsedTime(started, _timeProvider.GetTimestamp()), _storeName);
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            return true;
        }
        catch (Exception)
        {
            _monitor.RecordFailed();

            if (Interlocked.Increment(ref _consecutiveFailures) >= FailureThreshold)
            {
                Interlocked.Exchange(
                    ref _degradedUntilTicks,
                    _timeProvider.GetUtcNow().Ticks + DegradeDuration.Ticks);
            }

            return false;
        }
    }

    private bool TryDequeue([NotNullWhen(true)] out RunesvanerRequestRecord? record)
    {
        lock (_gate)
        {
            if (!_queue.TryDequeue(out record))
            {
                _monitor.SetQueueLength(0);
                return false;
            }

            // Counted while still inside the lock, so a flush can never observe an empty queue with a record
            // that has left the queue but not yet been written.
            _outstanding++;
            _monitor.SetQueueLength(_queue.Count);
            return true;
        }
    }

    private bool IsDegraded()
    {
        var until = Interlocked.Read(ref _degradedUntilTicks);

        if (until == 0)
        {
            return false;
        }

        if (_timeProvider.GetUtcNow().Ticks < until)
        {
            return true;
        }

        Interlocked.Exchange(ref _degradedUntilTicks, 0);
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        return false;
    }
}
