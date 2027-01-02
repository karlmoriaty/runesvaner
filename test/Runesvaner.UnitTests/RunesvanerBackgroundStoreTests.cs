using Runesvaner;

namespace Runesvaner.UnitTests;

public sealed class RunesvanerBackgroundStoreTests
{
    [Fact]
    public async Task FlushesQueuedRecordsToInnerStore()
    {
        var inner = new InMemoryRunesvanerStore();
        using var store = new RunesvanerBackgroundStore(
            inner,
            new RunesvanerOptions { BackgroundQueueCapacity = 8 });

        for (var i = 0; i < 3; i++)
        {
            await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
        }

        await store.FlushAsync(TestContext.Current.CancellationToken);

        var records = await inner.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken);
        var snapshot = store.Monitor.Snapshot();

        Assert.Equal(3, records.Count);
        Assert.Equal(3, snapshot.Written);
        Assert.Equal(0, snapshot.Dropped);
        Assert.Equal(0, snapshot.Failed);
    }

    [Fact]
    public async Task DropsOldestRecordWhenQueueIsFull()
    {
        var inner = new BlockingStore();

        try
        {
            using var store = new RunesvanerBackgroundStore(
                inner,
                new RunesvanerOptions { BackgroundQueueCapacity = 1 });

            for (var i = 0; i < 3; i++)
            {
                await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
            }

            Assert.True(store.Monitor.Snapshot().Dropped >= 1);

            inner.Release();
            await store.FlushAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            inner.Release();
        }
    }

    [Fact]
    public async Task CountsFailuresWithoutBreakingCaller()
    {
        using var store = new RunesvanerBackgroundStore(
            new ThrowingStore(),
            new RunesvanerOptions { BackgroundQueueCapacity = 8 });

        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);
        await store.FlushAsync(TestContext.Current.CancellationToken);

        var snapshot = store.Monitor.Snapshot();

        Assert.Equal(1, snapshot.Enqueued);
        Assert.Equal(0, snapshot.Written);
        Assert.Equal(1, snapshot.Failed);
    }

    [Fact]
    public async Task DegradedWriterBuffersRecordsAndDrainsThemInOrderOnRecovery()
    {
        var inner = new SwitchableStore();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        using var store = new RunesvanerBackgroundStore(
            inner,
            new RunesvanerOptions { BackgroundQueueCapacity = 8 },
            timeProvider: clock);

        for (var i = 0; i < 5; i++)
        {
            await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
        }

        await WaitUntil(() => store.Monitor.Snapshot().Failed == 5);
        // Let the writer observe the fifth failure and open the 30-second circuit-breaker window.
        await Task.Delay(25, TestContext.Current.CancellationToken);

        await store.WriteAsync(CreateRecord(5), TestContext.Current.CancellationToken);
        await store.WriteAsync(CreateRecord(6), TestContext.Current.CancellationToken);
        await WaitUntil(() => store.Monitor.Snapshot().QueueLength == 0);
        await Task.Delay(25, TestContext.Current.CancellationToken);

        var buffered = store.Monitor.Snapshot();
        Assert.Equal(7, buffered.Enqueued);
        Assert.Equal(5, buffered.Failed);
        Assert.Equal(0, buffered.Dropped);
        Assert.Equal(0, buffered.Written);

        // A flush must not claim durability while the degraded buffer still holds records.
        using (var shortLived = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await store.FlushAsync(shortLived.Token));
        }

        Assert.Empty(inner.Written);

        // Window closes and storage recovers: parked work drains in arrival order.
        inner.FailWrites = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        await store.FlushAsync(TestContext.Current.CancellationToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var written = inner.Written;
        var snapshot = store.Monitor.Snapshot();

        Assert.Equal(["model-5", "model-6"], written.Select(record => record.RequestModel));
        Assert.Equal(2, snapshot.Written);
        Assert.Equal(5, snapshot.Failed);
        Assert.Equal(0, snapshot.Dropped);
    }

    [Fact]
    public async Task DegradedBufferOverflowIsBoundedAndCountedSeparatelyFromQueueOverflow()
    {
        var inner = new SwitchableStore();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var monitor = new RunesvanerSelfMonitor();
        var observer = new RecordingObserver();
        monitor.Observer = observer;

        using var store = new RunesvanerBackgroundStore(
            inner,
            new RunesvanerOptions { BackgroundQueueCapacity = 3 },
            monitor,
            clock);

        for (var i = 0; i < 5; i++)
        {
            // Wait for each failure before enqueueing the next: the queue capacity is 3, and a burst would
            // be an ordinary queue overflow rather than the failure path under test.
            await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
            var expectedFailures = i + 1;
            await WaitUntil(() => store.Monitor.Snapshot().Failed == expectedFailures);
        }

        await Task.Delay(25, TestContext.Current.CancellationToken);

        // Three records fill the degraded buffer; the fourth evicts the oldest parked record.
        for (var i = 5; i < 8; i++)
        {
            await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
            await WaitUntil(() => store.Monitor.Snapshot().QueueLength == 0);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, store.Monitor.Snapshot().Dropped);

        await store.WriteAsync(CreateRecord(8), TestContext.Current.CancellationToken);
        await WaitUntil(() => observer.Drops.Length == 1);

        var degradedDrops = store.Monitor.Snapshot();
        Assert.Equal(1, degradedDrops.Dropped);
        Assert.Equal(["degraded"], observer.Drops);
        Assert.DoesNotContain(RunesvanerDropReasons.QueueFull, observer.Drops);

        inner.FailWrites = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        await store.FlushAsync(TestContext.Current.CancellationToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var written = inner.Written;
        var snapshot = store.Monitor.Snapshot();

        // Oldest parked record (model-5) was evicted; the remaining three arrived in order.
        Assert.Equal(["model-6", "model-7", "model-8"], written.Select(record => record.RequestModel));
        Assert.Equal(snapshot.Enqueued, snapshot.Written + snapshot.Dropped + snapshot.Failed);
        Assert.Equal(3, snapshot.Written);
        Assert.Equal(1, snapshot.Dropped);
        Assert.Equal(5, snapshot.Failed);
    }

    [Fact]
    public async Task DisposeAccountsForWorkParkedInTheDegradedBuffer()
    {
        var inner = new SwitchableStore();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var store = new RunesvanerBackgroundStore(
            inner,
            new RunesvanerOptions
            {
                BackgroundQueueCapacity = 8,
                BackgroundDrainTimeout = TimeSpan.FromMilliseconds(300),
            },
            timeProvider: clock);

        for (var i = 0; i < 5; i++)
        {
            await store.WriteAsync(CreateRecord(i), TestContext.Current.CancellationToken);
        }

        await WaitUntil(() => store.Monitor.Snapshot().Failed == 5);
        await Task.Delay(25, TestContext.Current.CancellationToken);

        await store.WriteAsync(CreateRecord(5), TestContext.Current.CancellationToken);
        await WaitUntil(() => store.Monitor.Snapshot().QueueLength == 0);
        await Task.Delay(25, TestContext.Current.CancellationToken);

        store.Dispose();

        var snapshot = store.Monitor.Snapshot();
        Assert.Equal(snapshot.Enqueued, snapshot.Written + snapshot.Dropped + snapshot.Failed);
        Assert.True(snapshot.Failed + snapshot.Dropped >= 6);
    }

    [Fact]
    public async Task AcceptsWritesAfterDisposeWithoutThrowing()
    {
        var store = new RunesvanerBackgroundStore(
            new InMemoryRunesvanerStore(),
            new RunesvanerOptions { BackgroundQueueCapacity = 4 });

        store.Dispose();
        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);

        Assert.True(store.Monitor.Snapshot().Dropped >= 1);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMilliseconds = 5_000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;

        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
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
        400,
        "Ok",
        new RunesvanerUsage(100, 50, null, null, UsageSource.Provider),
        [new RunesvanerSegment(SegmentKind.Generation, 0, 1_200, false, SegmentMeasurement.Stopwatch)],
        null,
        null,
        null,
        "background-test");

    private sealed class BlockingStore : IRunesvanerStore
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
            => new(_release.Task);

        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public void Release() => _release.TrySetResult();
    }

    /// <summary>Store whose writes fail until the test says storage recovered.</summary>
    private sealed class SwitchableStore : IRunesvanerStore
    {
        private readonly List<RunesvanerRequestRecord> _written = [];
        private volatile bool _failWrites = true;

        public bool FailWrites
        {
            get => _failWrites;
            set => _failWrites = value;
        }

        public IReadOnlyList<RunesvanerRequestRecord> Written
        {
            get
            {
                lock (_written)
                {
                    return [.. _written];
                }
            }
        }

        public ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
        {
            if (_failWrites)
            {
                return ValueTask.FromException(new IOException("intentional storage failure"));
            }

            lock (_written)
            {
                _written.Add(record);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private long _utcTicks = now.UtcTicks;

        public override DateTimeOffset GetUtcNow()
            => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _utcTicks, by.Ticks);
    }

    private sealed class RecordingObserver : IRunesvanerCollectorObserver
    {
        private readonly List<string> _drops = [];

        public string[] Drops
        {
            get
            {
                lock (_drops)
                {
                    return [.. _drops];
                }
            }
        }

        public void OnDropped(string reason)
        {
            lock (_drops)
            {
                _drops.Add(reason);
            }
        }

        public void OnWriteCompleted(TimeSpan elapsed, string store)
        {
        }
    }

    private sealed class ThrowingStore : IRunesvanerStore
    {
        public ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException(new InvalidOperationException("intentional failure"));

        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}