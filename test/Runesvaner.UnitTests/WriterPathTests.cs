using System.Diagnostics;
using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the two guarantees docs/03-prd.md states for the collection pipeline: persistence must not run on
/// the caller's thread, and every record must be accounted for as written, dropped, or failed.
/// </summary>
public sealed class WriterPathTests
{
    [Fact]
    public async Task RecorderCompletesWhileTheStoreIsStillWriting()
    {
        var gate = new GateStore();
        var recorder = new RunesvanerRecorder(gate, new RunesvanerOptions());

        // Run the call away from the test thread and bound it: a regression that blocks the caller has to
        // fail the test rather than hang the runner.
        var elapsed = await Task.Run(() =>
        {
            using var request = recorder.StartRequest(Info());
            var started = Stopwatch.GetTimestamp();
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
            return Stopwatch.GetElapsedTime(started);
        }, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // The write is held open by the gate, so returning quickly can only come from not waiting on it.
        Assert.True(elapsed < TimeSpan.FromSeconds(1), $"Complete blocked the caller for {elapsed.TotalMilliseconds}ms");
        Assert.Empty(gate.Written);

        gate.Release();
        await WaitUntil(() => gate.Written.Count == 1);
    }

    [Fact]
    public async Task RecorderCountsAWriteThatThrowsAfterTheCallerReturned()
    {
        var gate = new GateStore
        {
            FailOnWrite = true,
        };

        var recorder = new RunesvanerRecorder(gate, new RunesvanerOptions());

        await Task.Run(() =>
        {
            using var request = recorder.StartRequest(Info());
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        gate.Release();
        await WaitUntil(() => recorder.Monitor.Snapshot().Failed == 1);

        // Losing records is survivable; losing the knowledge that they were lost is not.
        Assert.Equal(1, recorder.Monitor.Snapshot().Failed);
        Assert.Empty(gate.Written);
    }

    [Fact]
    public async Task RecorderCountsASynchronousStoreFailure()
    {
        var recorder = new RunesvanerRecorder(new ThrowingStore(), new RunesvanerOptions());

        using (var request = recorder.StartRequest(Info()))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }

        var snapshot = recorder.Monitor.Snapshot();
        Assert.Equal(1, snapshot.Failed);
        Assert.Equal(0, snapshot.Written);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task FlushDoesNotClaimDurabilityWhileARecordIsInFlight()
    {
        var gate = new GateStore();
        using var store = new RunesvanerBackgroundStore(
            gate,
            new RunesvanerOptions { BackgroundQueueCapacity = 8, BackgroundDrainTimeout = TimeSpan.FromSeconds(2) });

        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);
        await WaitUntil(() => store.Monitor.Snapshot().QueueLength == 0);

        var flush = store.FlushAsync(TestContext.Current.CancellationToken).AsTask();

        // The queue is empty here; only an in-flight counter can tell that the record is still unwritten.
        var stillWaiting = Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        var first = await Task.WhenAny(flush, stillWaiting);

        Assert.True(
            ReferenceEquals(first, stillWaiting),
            "flush reported success while the write was still in flight");

        gate.Release();
        await flush.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(1, store.Monitor.Snapshot().Written);
        Assert.Single(gate.Written);
    }

    [Fact]
    public async Task DisposeAccountsForEveryEnqueuedRecord()
    {
        var gate = new GateStore();
        var store = new RunesvanerBackgroundStore(
            gate,
            new RunesvanerOptions
            {
                BackgroundQueueCapacity = 8,
                BackgroundDrainTimeout = TimeSpan.FromMilliseconds(300),
            });

        for (var i = 0; i < 4; i++)
        {
            await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
        }

        // Writes stay blocked, so shutdown has to classify everything it cannot finish.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        store.Dispose();
        stopwatch.Stop();

        var snapshot = store.Monitor.Snapshot();

        Assert.True(
            snapshot.Enqueued == snapshot.Written + snapshot.Dropped + snapshot.Failed,
            $"enqueued {snapshot.Enqueued} but accounted {snapshot.Written}+{snapshot.Dropped}+{snapshot.Failed}");
        Assert.True(snapshot.Dropped >= 1, "records abandoned at shutdown were not counted");

        // The drain is bounded by the configured timeout, not by a stuck disk.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(8), $"shutdown took {stopwatch.ElapsedMilliseconds}ms");

        gate.Release();
    }

    [Fact]
    public async Task ShutdownDoesNotCancelAWriteThatAlreadyReachedStorage()
    {
        var gate = new GateStore();

        using (var store = new RunesvanerBackgroundStore(
                   gate,
                   new RunesvanerOptions
                   {
                       BackgroundQueueCapacity = 8,
                       BackgroundDrainTimeout = TimeSpan.FromSeconds(2),
                   }))
        {
            await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);
            await WaitUntil(() => gate.Attempts == 1);
        }

        gate.Release();

        // Cancelling the pump used to cancel writes that had reached storage, turning an orderly shutdown into
        // lost records.
        Assert.False(gate.SawCancellableToken);
        await WaitUntil(() => gate.Written.Count == 1);
    }

    private static RunesvanerRequestInfo Info()
        => new(RunesvanerOperation.Chat, "test", "model-1", null);

    private static async Task WaitUntil(Func<bool> condition, int timeoutMilliseconds = 5_000)
    {
        var deadline = Environment.TickCount + timeoutMilliseconds;

        while (!condition())
        {
            if (Environment.TickCount > deadline)
            {
                throw new TimeoutException("Condition was not reached in time.");
            }

            await Task.Delay(10);
        }
    }

    private static RunesvanerRequestRecord CreateRecord(int index) => new(
        "runesvaner.request.v1",
        Guid.NewGuid().ToString("N"),
        "Chat",
        "test",
        "model-" + index,
        "model-" + index,
        DateTimeOffset.UtcNow,
        1_200,
        null,
        "Ok",
        null,
        [],
        null,
        null,
        null,
        "writer-path");

    private sealed class GateStore : IRunesvanerStore
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly List<RunesvanerRequestRecord> _written = [];

        private int _attempts;

        public bool FailOnWrite { get; init; }

        public List<RunesvanerRequestRecord> Written => [.. _written];

        public int Attempts => Volatile.Read(ref _attempts);

        public bool SawCancellableToken { get; private set; }

        public void Release() => _release.TrySetResult();

        public async ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            SawCancellableToken |= cancellationToken.CanBeCanceled;

            // The token is observed before awaiting so a cancelled shutdown shows up as a cancelled write
            // rather than as a completed one.
            cancellationToken.ThrowIfCancellationRequested();

            await _release.Task.ConfigureAwait(false);

            if (FailOnWrite)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException("intentional storage failure");
            }

            lock (_written)
            {
                _written.Add(record);
            }
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class ThrowingStore : IRunesvanerStore
    {
        public ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException(new InvalidOperationException("intentional failure"));

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
