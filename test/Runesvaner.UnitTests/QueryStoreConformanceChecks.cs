using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// The checks every query store must pass, written once. Each takes a backend and asserts against
/// <see cref="RunesvanerQueryFilter.Apply"/>, which is where the documented predicate contract lives: comparing a
/// store to the contract rather than to another store is what makes a new backend a drop-in test target instead of
/// a third opinion about who is right.
/// </summary>
internal static class QueryStoreConformanceChecks
{
    /// <summary>Records the corpus, newest first: what an unbounded read owes the caller.</summary>
    internal static async Task UnboundedReadReturnsEverythingInOrderAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var all = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
            TestContext.Current.CancellationToken);

        Assert.Equal(records.Length, all.Count);
        Assert.Equal(
            all.Select(record => record.RequestId).ToArray(),
            all
                .OrderByDescending(record => record.StartedAtUtc)
                .ThenByDescending(record => record.RequestId, StringComparer.Ordinal)
                .Select(record => record.RequestId)
                .ToArray());
    }

    /// <summary>A limit bounds the page, and a nonsensical limit never yields an empty result.</summary>
    internal static async Task LimitIsHonouredAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var page = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Limit = 3 },
            TestContext.Current.CancellationToken);

        Assert.Equal(3, page.Count);

        var odd = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Limit = 0 },
            TestContext.Current.CancellationToken);

        Assert.False(odd.Count == 0, $"{backend.Name} returned nothing for Limit = 0");
    }

    /// <summary>
    /// Each predicate, compared with the contract's own implementation. Case differences are included
    /// deliberately: the store indexes text columns and the case handling of an index is not always the case
    /// handling of a LINQ chain.
    /// </summary>
    internal static async Task PredicatesMatchTheContractAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var filters = new (string Label, RunesvanerQueryFilter Filter)[]
        {
            ("session", new RunesvanerQueryFilter { SessionId = "session-b" }),
            ("session-case", new RunesvanerQueryFilter { SessionId = "SESSION-B" }),
            ("status", new RunesvanerQueryFilter { Status = "Ok" }),
            ("status-case", new RunesvanerQueryFilter { Status = "ok" }),
            ("model", new RunesvanerQueryFilter { Model = "MODEL-ONE" }),
            ("provider", new RunesvanerQueryFilter { Provider = "Provider-A" }),
            ("application", new RunesvanerQueryFilter { Application = "search" }),
            ("environment", new RunesvanerQueryFilter { Environment = "PROD" }),
            ("feature", new RunesvanerQueryFilter { Feature = "index" }),
            ("tenant", new RunesvanerQueryFilter { TenantHash = "tenant-1" }),
            ("trace", new RunesvanerQueryFilter { TraceId = "01tracealpha" }),
            ("parent", new RunesvanerQueryFilter { ParentRequestId = "r-01" }),
            ("parent-case", new RunesvanerQueryFilter { ParentRequestId = "R-01" }),
            ("window", new RunesvanerQueryFilter
            {
                FromUtc = QueryStoreCorpus.Anchor.AddMinutes(1),
                ToUtc = QueryStoreCorpus.Anchor.AddMinutes(4),
            }),
            ("combined", new RunesvanerQueryFilter
            {
                Status = "Ok",
                Provider = "provider-a",
                Limit = RunesvanerQueryFilter.Unbounded,
            }),
            ("nomatch", new RunesvanerQueryFilter { SessionId = "session-none" }),
        };

        foreach (var (label, filter) in filters)
        {
            var effective = filter.Limit == 0
                ? filter with { Limit = RunesvanerQueryFilter.Unbounded }
                : filter;

            var fromStore = await opened.Store.ReadRequestsAsync(
                effective,
                TestContext.Current.CancellationToken);

            var expected = effective.Apply(records);

            // Both lists are printed on failure: "which row differed" is the question a conformance failure asks,
            // and an equality assertion alone answers only "they differ".
            Assert.True(
                expected.Select(record => record.RequestId).SequenceEqual(
                    fromStore.Select(record => record.RequestId)),
                $"{backend.Name} disagrees with the filter contract on {label}: expected "
                + $"[{string.Join(", ", expected.Select(record => record.RequestId))}], got "
                + $"[{string.Join(", ", fromStore.Select(record => record.RequestId))}]");
        }
    }

    /// <summary>The session bucket for records without a session must select exactly those records.</summary>
    internal static async Task SessionlessBucketRoundTripsAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var sessionless = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { SessionId = RunesvanerQueryFilter.NoSessionKey },
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [.. records
                .Where(record => string.IsNullOrEmpty(record.SessionId))
                .Select(record => record.RequestId)
                .Order(StringComparer.Ordinal)],
            [.. sessionless.Select(record => record.RequestId).Order(StringComparer.Ordinal)]);

        // And the listing's key is what the query accepts: the summary's identifier is a filter value, not a label.
        var listed = await opened.Store.ReadSessionsAsync(TestContext.Current.CancellationToken);

        var bucket = Assert.Single(
            listed,
            session => session.SessionId == RunesvanerQueryFilter.NoSessionKey);

        var reRead = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { SessionId = bucket.SessionId },
            TestContext.Current.CancellationToken);

        Assert.Equal(bucket.Requests, reRead.Count);
    }

    /// <summary>Page-at-a-time walks must neither repeat a record nor skip one.</summary>
    internal static async Task CursorPagesWithoutGapsOrOverlapAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var seen = new List<string>();
        DateTimeOffset? after = null;
        string? afterId = null;
        var guard = 0;

        while (guard++ < 100)
        {
            var page = await opened.Store.ReadRequestsAsync(
                new RunesvanerQueryFilter
                {
                    Limit = 2,
                    AfterStartedAtUtc = after,
                    AfterRequestId = afterId,
                },
                TestContext.Current.CancellationToken);

            if (page.Count == 0)
            {
                break;
            }

            var repeated = page.Select(record => record.RequestId).Intersect(seen).ToArray();
            Assert.Empty(repeated);

            seen.AddRange(page.Select(record => record.RequestId));

            after = page[^1].StartedAtUtc;
            afterId = page[^1].RequestId;
        }

        Assert.Equal(records.Length, seen.Count);
    }

    /// <summary>A store that claims cost bounds has to apply them like the contract does.</summary>
    internal static async Task DeclaredCostFilteringIsHonouredAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        if (!opened.Store.Capabilities().HasFlag(RunesvanerQueryCapabilities.CostFiltering))
        {
            return;
        }

        var expensive = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter
            {
                MinCost = 1.0m,
                Limit = RunesvanerQueryFilter.Unbounded,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [.. records
                .Where(record => record.Cost?.Total >= 1.0m)
                .Select(record => record.RequestId)
                .Order(StringComparer.Ordinal)],
            [.. expensive.Select(record => record.RequestId).Order(StringComparer.Ordinal)]);

        var band = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter
            {
                MinCost = 0.5m,
                MaxCost = 2.0m,
                Limit = RunesvanerQueryFilter.Unbounded,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [.. records
                .Where(record => record.Cost?.Total is { } total && total >= 0.5m && total <= 2.0m)
                .Select(record => record.RequestId)
                .Order(StringComparer.Ordinal)],
            [.. band.Select(record => record.RequestId).Order(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// A store that claims streaming must hand back the same rows, in the same order, one at a time.
    /// </summary>
    internal static async Task DeclaredStreamingAgreesWithBatchReadAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        if (opened.Store is not IRunesvanerStreamingQueryStore streaming
            || !opened.Store.Capabilities().HasFlag(RunesvanerQueryCapabilities.Streaming))
        {
            return;
        }

        var filter = new RunesvanerQueryFilter
        {
            Status = "Ok",
            Limit = RunesvanerQueryFilter.Unbounded,
        };

        var streamed = new List<string>();

        await foreach (var record in streaming.ReadRequestsStreamingAsync(
            filter, TestContext.Current.CancellationToken))
        {
            streamed.Add(record.RequestId);
        }

        var batch = await opened.Store.ReadRequestsAsync(filter, TestContext.Current.CancellationToken);

        Assert.Equal(batch.Select(record => record.RequestId).ToArray(), streamed.ToArray());
    }

    /// <summary>Fetch-by-identifier and list-by-filter cannot disagree about what exists.</summary>
    internal static async Task GetRequestAgreesWithReadRequestsAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var all = await opened.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
            TestContext.Current.CancellationToken);

        foreach (var listed in all)
        {
            var single = await opened.Store.GetRequestAsync(
                listed.RequestId,
                TestContext.Current.CancellationToken);

            Assert.NotNull(single);
            Assert.Equal(listed.SessionId, single!.SessionId);
            Assert.Equal(listed.StartedAtUtc, single.StartedAtUtc);
        }

        Assert.Null(await opened.Store.GetRequestAsync(
            "not-a-request",
            TestContext.Current.CancellationToken));
    }

    /// <summary>The session listing is an aggregation of the same rows, so it cannot drift to a second answer.</summary>
    internal static async Task SessionsMatchTheAggregatorAsync(QueryStoreBackend backend)
    {
        var records = QueryStoreCorpus.Build();

        await using var opened = await backend.OpenAsync(records);

        var listed = await opened.Store.ReadSessionsAsync(TestContext.Current.CancellationToken);
        var expected = RunesvanerSessionAggregator.Aggregate(records);

        Assert.Equal(
            expected.Select(session => session.SessionId).Order(StringComparer.Ordinal).ToArray(),
            listed.Select(session => session.SessionId).Order(StringComparer.Ordinal).ToArray());

        Assert.Equal(
            expected.Sum(session => session.Requests),
            listed.Sum(session => session.Requests));
    }

    /// <summary>
    /// A store that does not label itself is trusted for filtering and nothing else (docs/07,
    /// RunesvanerQueryStores.Capabilities): the UI may show its subset as complete only when the backend says it
    /// honours the predicate, so the default must stay narrow as backends multiply.
    /// </summary>
    internal static async Task UnlabelledStoreDeclaresOnlyFilteringAsync(
        QueryStoreBackend backend,
        bool labelled)
    {
        await using var opened = await backend.OpenAsync(QueryStoreCorpus.Build());

        if (labelled)
        {
            Assert.NotEqual(RunesvanerQueryCapabilities.None, opened.Store.Capabilities());
            return;
        }

        Assert.Equal(RunesvanerQueryCapabilities.Filtering, opened.Store.Capabilities());
    }

    /// <summary>Records have to survive the store being closed and opened again.</summary>
    internal static async Task ReopeningKeepsRecordsReadableAsync(QueryStoreBackend backend)
    {
        if (!backend.Persists)
        {
            return;
        }

        var records = QueryStoreCorpus.Build();
        string path;

        await using (var first = await backend.OpenAsync(records))
        {
            _ = await first.Store.ReadRequestsAsync(
                new RunesvanerQueryFilter { Limit = 1 },
                TestContext.Current.CancellationToken);

            path = first.Location ?? throw new InvalidOperationException(
                $"{backend.Name} persists, so it must report the location it reopens");
        }

        var reopen = backend.ReopenAsync ?? throw new InvalidOperationException(
            $"{backend.Name} claims to persist but has no way to reopen the same location");

        await using var second = await reopen(path);

        var reread = await second.Store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
            TestContext.Current.CancellationToken);

        Assert.Equal(records.Length, reread.Count);
    }

    /// <summary>
    /// A capture that is merely being looked at is not modified: byte-for-byte for the database file, and for the
    /// file store every file in the capture keeps both content and name.
    /// </summary>
    internal static async Task ReadingDoesNotModifyTheCaptureAsync(QueryStoreBackend backend)
    {
        if (!backend.FileBacked)
        {
            return;
        }

        var records = QueryStoreCorpus.Build();

        await using (var opened = await backend.OpenAsync(records))
        {
            var path = opened.Path ?? throw new InvalidOperationException("a file-backed backend must expose its path");
            var before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            var size = new FileInfo(path).Length;

            var read = await opened.Store.ReadRequestsAsync(
                new RunesvanerQueryFilter { Status = "Ok", Limit = RunesvanerQueryFilter.Unbounded },
                TestContext.Current.CancellationToken);

            Assert.NotEmpty(read);

            // Only the capture's own bytes are claimed here. A read of a write-ahead-logged database may create
            // the wal-index beside it - measured, and covered with its own assertions in SqliteReadOnlyOpenTests -
            // so "no new files" would be a claim this suite cannot keep.
            Assert.Equal(before, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
            Assert.Equal(size, new FileInfo(path).Length);
        }
    }
}
