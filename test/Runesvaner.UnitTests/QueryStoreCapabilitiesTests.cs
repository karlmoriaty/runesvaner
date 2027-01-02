using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

public sealed class QueryStoreCapabilitiesTests
{
    [Fact]
    public void BuiltInStoresDeclareWhatTheyActuallyDo()
    {
        var directory = CreateDirectory("caps");

        try
        {
            using var sqlite = new SqliteRunesvanerStore(Path.Combine(directory, "caps.db"));
            var jsonl = new JsonlRunesvanerQueryStore(directory);
            var memory = new InMemoryRunesvanerStore();

            Assert.Equal(
                RunesvanerQueryCapabilities.Filtering
                    | RunesvanerQueryCapabilities.KeysetPaging
                    | RunesvanerQueryCapabilities.StoragePushdown
                    | RunesvanerQueryCapabilities.CostFiltering
                    | RunesvanerQueryCapabilities.Streaming,
                sqlite.Capabilities());

            Assert.Equal(
                RunesvanerQueryCapabilities.Filtering
                    | RunesvanerQueryCapabilities.KeysetPaging
                    | RunesvanerQueryCapabilities.CostFiltering
                    | RunesvanerQueryCapabilities.Streaming,
                jsonl.Capabilities());

            Assert.Equal(
                RunesvanerQueryCapabilities.Filtering
                    | RunesvanerQueryCapabilities.KeysetPaging
                    | RunesvanerQueryCapabilities.CostFiltering
                    | RunesvanerQueryCapabilities.Streaming,
                memory.Capabilities());

            // Only SQLite evaluates in storage; claiming otherwise would promise bounded memory it cannot give.
            Assert.False(jsonl.Capabilities().HasFlag(RunesvanerQueryCapabilities.StoragePushdown));
            Assert.False(memory.Capabilities().HasFlag(RunesvanerQueryCapabilities.StoragePushdown));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AStoreThatDeclaresNothingIsNotTrustedWithMore()
    {
        var silent = new SilentStore(3);

        var capabilities = ((IRunesvanerQueryStore)silent).Capabilities();

        // Trusting an unlabelled store with paging or streaming would silently drop records past the first page.
        Assert.Equal(RunesvanerQueryCapabilities.Filtering, capabilities);
    }

    [Fact]
    public async Task StreamingAndSingleReadReturnTheSameSetForTheSameFilter()
    {
        var directory = CreateDirectory("stream");
        var start = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        try
        {
            using var store = new SqliteRunesvanerStore(Path.Combine(directory, "stream.db"));

            // More rows than one streaming page, so the paging loop is really exercised.
            for (var i = 0; i < 550; i++)
            {
                await store.WriteAsync(
                    Record($"row-{i:000}", i % 2 == 0 ? "alpha" : "beta", start.AddSeconds(i)),
                    TestContext.Current.CancellationToken);
            }

            var filter = new RunesvanerQueryFilter
            {
                Application = "alpha",
                Limit = RunesvanerQueryFilter.Unbounded,
            };

            var streamed = new List<string>();

            await foreach (var record in store.ReadAllMatchingAsync(filter, TestContext.Current.CancellationToken))
            {
                streamed.Add(record.RequestId);
            }

            var batch = await store.ReadRequestsAsync(
                filter with { Limit = RunesvanerQueryFilter.Unbounded },
                TestContext.Current.CancellationToken);

            Assert.Equal(batch.Select(record => record.RequestId), streamed);
            Assert.Equal(275, streamed.Count);
            Assert.Equal("row-548", streamed[0]);
            Assert.Equal("row-000", streamed[^1]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PagingStopsAtOnePageWhenTheStoreCannotKeyset()
    {
        // The store honours a limit but ignores a cursor; without the capability flag the caller would loop
        // over the same first page forever, so it reads once instead.
        var store = new SilentStore(500);

        var ids = new List<string>();

        await foreach (var record in store.ReadAllMatchingAsync(
                           new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
                           TestContext.Current.CancellationToken))
        {
            ids.Add(record.RequestId);
        }

        Assert.Equal(200, ids.Count);
    }

    [Fact]
    public async Task PagingContinuesWhenTheStoreHonoursTheCursor()
    {
        var store = new PagingStore(450);

        var ids = new List<string>();

        await foreach (var record in store.ReadAllMatchingAsync(
                           new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
                           TestContext.Current.CancellationToken))
        {
            ids.Add(record.RequestId);
        }

        Assert.Equal(450, ids.Count);
        Assert.Equal(Enumerable.Range(0, 450).Select(i => $"row-{i:000}").Reverse(), ids);
    }

    [Fact]
    public async Task CostFilteringIsHonouredByEveryBuiltInStore()
    {
        var directory = CreateDirectory("costcaps");
        var started = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        try
        {
            using var sqlite = new SqliteRunesvanerStore(Path.Combine(directory, "cost.db"));
            var jsonlDirectory = CreateDirectory("costjsonl");

            var jsonlStore = new JsonlRunesvanerStore(jsonlDirectory);
            var jsonl = new JsonlRunesvanerQueryStore(jsonlDirectory);
            var memory = new InMemoryRunesvanerStore();

            foreach (var (id, amount) in new[] { ("cheap", 0.001m), ("pricey", 5.0m) })
            {
                await sqlite.WriteAsync(RecordCosted(id, amount, started), TestContext.Current.CancellationToken);
                await jsonlStore.WriteAsync(RecordCosted(id, amount, started), TestContext.Current.CancellationToken);
                await memory.WriteAsync(RecordCosted(id, amount, started), TestContext.Current.CancellationToken);
            }

            var filter = new RunesvanerQueryFilter { MinCost = 1m };

            foreach (IRunesvanerQueryStore store in new IRunesvanerQueryStore[] { sqlite, jsonl, memory })
            {
                Assert.True(store.Capabilities().HasFlag(RunesvanerQueryCapabilities.CostFiltering));

                var ids = new List<string>();

                await foreach (var record in store.ReadAllMatchingAsync(filter, TestContext.Current.CancellationToken))
                {
                    ids.Add(record.RequestId);
                }

                Assert.Equal(new[] { "pricey" }, ids);
            }

            Directory.Delete(jsonlDirectory, recursive: true);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAllMatchingAsyncReturnsEveryRecordFromStreamingStores()
    {
        // Regression: the streaming path used to zero the limit, which QueryFilter.Apply reads as "one
        // record". Studio's /api/costs then summarised a single record while the rest of the page showed all.
        var directory = CreateDirectory("readall-stream");
        var started = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        try
        {
            var jsonlStore = new JsonlRunesvanerStore(directory);
            var jsonl = new JsonlRunesvanerQueryStore(directory);
            var memory = new InMemoryRunesvanerStore();

            foreach (var (id, amount) in new[] { ("a", 0.1m), ("b", 0.2m), ("c", 0.3m) })
            {
                var record = RecordCosted(id, amount, started);
                await jsonlStore.WriteAsync(record, TestContext.Current.CancellationToken);
                await memory.WriteAsync(record, TestContext.Current.CancellationToken);
            }

            foreach (IRunesvanerQueryStore store in new IRunesvanerQueryStore[] { jsonl, memory })
            {
                var ids = new List<string>();

                await foreach (var record in store.ReadAllMatchingAsync(
                                   new RunesvanerQueryFilter { Limit = 1 },
                                   TestContext.Current.CancellationToken))
                {
                    ids.Add(record.RequestId);
                }

                Assert.Equal(3, ids.Count);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AggregateAsyncMatchesTheBatchAggregatorOnStreamsOfAnyShape()
    {
        var started = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var records = new[]
        {
            RecordCosted("a", 1.0m, started),
            RecordCosted("b", 2.0m, started),
            RecordCosted("c", 0.5m, started),
        };

        IReadOnlyList<RunesvanerCostSummary> batch = RunesvanerCostAggregator.Aggregate(records);
        var streamed = await RunesvanerCostAggregator.AggregateAsync(
            ToStreamAsync(records),
            TestContext.Current.CancellationToken);

        Assert.Equal(batch, streamed);

        Assert.Empty(await RunesvanerCostAggregator.AggregateAsync(
            ToStreamAsync(Array.Empty<RunesvanerRequestRecord>()),
            TestContext.Current.CancellationToken));
    }

    private static async IAsyncEnumerable<RunesvanerRequestRecord> ToStreamAsync(
        IEnumerable<RunesvanerRequestRecord> records)
    {
        foreach (var record in records)
        {
            await Task.Yield();
            yield return record;
        }
    }

    private static RunesvanerRequestRecord Record(string id, string application, DateTimeOffset startedAt) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        startedAt,
        1_000,
        null,
        "Ok",
        null,
        [],
        null,
        null,
        null,
        "session-caps",
        null,
        1,
        false,
        1,
        application);

    private static RunesvanerRequestRecord RecordCosted(string id, decimal total, DateTimeOffset startedAt) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        startedAt,
        1_000,
        null,
        "Ok",
        new RunesvanerUsage(10, 5, null, null, UsageSource.Provider),
        [],
        null,
        new CostBreakdown("USD", total, 0m, 0m, 0m, total, CostStatus.Known, "v1", "openai/gpt-5"),
        null,
        "session-caps");

    /// <summary>A store that implements the original surface only: no filter override, no labels.</summary>
    private sealed class SilentStore : IRunesvanerStore, IRunesvanerQueryStore
    {
        private readonly List<RunesvanerRequestRecord> _records = [];

        public SilentStore(int count)
        {
            var start = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

            for (var i = 0; i < count; i++)
            {
                _records.Add(Record($"row-{i:000}", "alpha", start.AddSeconds(i)));
            }

            _records.Reverse();
        }

        public ValueTask WriteAsync(RunesvanerRequestRecord record, CancellationToken cancellationToken = default)
        {
            _records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
            string? sessionId,
            int limit,
            CancellationToken cancellationToken = default)
            => new(_records.Take(Math.Max(1, limit)).ToArray());

        public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
            string requestId,
            CancellationToken cancellationToken = default)
            => new(_records.FirstOrDefault(record => record.RequestId == requestId));

        public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
            CancellationToken cancellationToken = default)
            => new(RunesvanerSessionAggregator.Aggregate(_records));
    }

    /// <summary>A store that labels itself and really does honour the keyset cursor.</summary>
    private sealed class PagingStore : IRunesvanerStore, IRunesvanerQueryStore, IRunesvanerCapabilityAwareQueryStore
    {
        private readonly List<RunesvanerRequestRecord> _records = [];

        public PagingStore(int count)
        {
            var start = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

            for (var i = 0; i < count; i++)
            {
                _records.Add(Record($"row-{i:000}", "alpha", start.AddSeconds(i)));
            }

            _records.Sort((left, right) => right.StartedAtUtc.CompareTo(left.StartedAtUtc));
        }

        public RunesvanerQueryCapabilities Capabilities
            => RunesvanerQueryCapabilities.Filtering | RunesvanerQueryCapabilities.KeysetPaging;

        public ValueTask WriteAsync(RunesvanerRequestRecord record, CancellationToken cancellationToken = default)
        {
            _records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
            string? sessionId,
            int limit,
            CancellationToken cancellationToken = default)
            => new(_records.Take(Math.Max(1, limit)).ToArray());

        public ValueTask<IReadOnlyList<RunesvanerRequestRecord>> ReadRequestsAsync(
            RunesvanerQueryFilter filter,
            CancellationToken cancellationToken = default)
        {
            IEnumerable<RunesvanerRequestRecord> selected = _records;

            if (filter.AfterStartedAtUtc is { } after)
            {
                selected = selected.Where(record =>
                    record.StartedAtUtc < after
                    || (record.StartedAtUtc == after
                        && string.CompareOrdinal(record.RequestId, filter.AfterRequestId) < 0));
            }

            if (filter.Limit > 0)
            {
                selected = selected.Take(filter.Limit);
            }

            return new ValueTask<IReadOnlyList<RunesvanerRequestRecord>>(selected.ToArray());
        }

        public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
            string requestId,
            CancellationToken cancellationToken = default)
            => new(_records.FirstOrDefault(record => record.RequestId == requestId));

        public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
            CancellationToken cancellationToken = default)
            => new(RunesvanerSessionAggregator.Aggregate(_records));
    }

    [Fact]
    public async Task CaptureSourcesResolveWhicheverBackendIsPresent()
    {
        var directory = CreateDirectory("resolve");
        var jsonlOnly = CreateDirectory("resolve-jsonl");

        try
        {
            Assert.Equal("jsonl", RunesvanerCaptureSources.Describe(directory));
            Assert.False(RunesvanerCaptureSources.HasSqliteDatabase(directory));
            Assert.Empty(RunesvanerCaptureSources.ReadAll(directory));

            using (var writer = new SqliteRunesvanerStore(
                       Path.Combine(directory, RunesvanerCaptureSources.DatabaseFileName)))
            {
                await writer.WriteAsync(
                    Record("resolved", "alpha", new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)),
                    TestContext.Current.CancellationToken);
            }

            Assert.Equal("sqlite", RunesvanerCaptureSources.Describe(directory));
            Assert.True(RunesvanerCaptureSources.HasSqliteDatabase(directory));

            var resolved = RunesvanerCaptureSources.ReadAll(directory);
            var record = Assert.Single(resolved);
            Assert.Equal("resolved", record.RequestId);

            // Studio and the CLI open through the same decision, so tooling cannot disagree about a directory.
            var opened = RunesvanerCaptureSources.Open(directory);
            Assert.IsType<SqliteRunesvanerStore>(opened);
            ((IDisposable)opened).Dispose();

            var jsonlOpened = RunesvanerCaptureSources.Open(jsonlOnly);
            Assert.IsType<JsonlRunesvanerQueryStore>(jsonlOpened);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
            Directory.Delete(jsonlOnly, recursive: true);
        }
    }

    private static string CreateDirectory(string label)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"runesvaner-{label}-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
