using System.Runtime.CompilerServices;
using Microsoft.Extensions.VectorData;
using Runesvaner;
using Runesvaner.VectorData;

namespace Runesvaner.IntegrationTests;

public sealed class VectorDataTests
{
    [Fact]
    public async Task Search_RecordsCollectionTopKAndDuration()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var searchable = new RunesvanerVectorSearchable<TestRecord>(
            new FakeSearchable(),
            recorder,
            "docs");

        var results = new List<VectorSearchResult<TestRecord>>();

        await foreach (var result in searchable.SearchAsync(
                           new ReadOnlyMemory<float>(new float[] { 1f, 2f, 3f }),
                           2,
                           cancellationToken: TestContext.Current.CancellationToken))
        {
            results.Add(result);
        }

        Assert.Equal(2, results.Count);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("VectorSearch", record.Operation);
        Assert.Equal("docs", record.Tags?["vector.collection"]);
        Assert.Equal("2", record.Tags?["vector.top_k"]);
        Assert.Equal("2", record.Tags?["vector.hits"]);
        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.VectorSearch);
        Assert.Equal("Ok", record.Status);
    }

    [Fact]
    public async Task Search_RecordsDecoratorAttributionAndMeasuredFactsWin()
    {
        // A retrieval used to carry no attribution at all: the decorator accepted a provider and nothing else, so
        // a store serving four features produced vectors indistinguishable from one another.
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var searchable = new RunesvanerVectorSearchable<TestRecord>(
            new FakeSearchable(),
            recorder,
            "docs",
            provider: "qdrant",
            endpoint: "https://store.example/collections/docs?api-key=secret&tenant=acme",
            tags: new Dictionary<string, string>
            {
                ["feature"] = "rag.search",
                ["runesvaner.tag.ticket"] = "OPS-4711",

                // A configured tag must not be able to make the record claim a top_k it did not search for.
                ["vector.top_k"] = "999",
            });

        await foreach (var unused in searchable.SearchAsync(
            new ReadOnlyMemory<float>(new float[] { 1f, 2f, 3f }),
            3,
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("qdrant", record.Provider);
        Assert.Equal("rag.search", record.Tags?["feature"]);
        Assert.Equal("OPS-4711", record.Tags?["ticket"]);

        // The query survives neither the endpoint tag nor the raw secret it carried.
        Assert.Equal("https://store.example/collections/docs", record.Tags?["endpoint"]);
        Assert.DoesNotContain("api-key", record.Tags?["endpoint"], StringComparison.Ordinal);
        Assert.Equal("3", record.Tags?["vector.top_k"]);
    }

    [Fact]
    public async Task Search_TenantAndUserReachTheHashedColumns()
    {
        // The same reserved-key handling the chat path gets: a vector record must not be the one place a raw
        // tenant identifier can be written, since collection contents are the most personal data in a store.
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(
            store,
            new RunesvanerOptions { IdentificationSalt = "vector-salt" });
        var searchable = new RunesvanerVectorSearchable<TestRecord>(
            new FakeSearchable(),
            recorder,
            "docs",
            tags: new Dictionary<string, string>
            {
                ["runesvaner.tenant"] = "acme-corp",
                ["runesvaner.user"] = "user-4711",
            });

        await foreach (var unused in searchable.SearchAsync(
            new ReadOnlyMemory<float>(new float[] { 1f }),
            2,
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.NotNull(record.TenantHash);
        Assert.NotNull(record.UserHash);
        Assert.Equal(16, record.TenantHash!.Length);
        Assert.Equal(16, record.UserHash!.Length);

        var values = string.Join("|", record.Tags!.Values);
        Assert.DoesNotContain("acme-corp", values, StringComparison.Ordinal);
        Assert.DoesNotContain("user-4711", values, StringComparison.Ordinal);
        Assert.Contains("docs", record.Tags["vector.collection"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_NestedInExistingContext_IsNotRecordedTwice()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var outer = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            "outer",
            "outer-model",
            null));

        using (RunesvanerRequestContext.Begin(outer))
        {
            var searchable = new RunesvanerVectorSearchable<TestRecord>(
                new FakeSearchable(),
                recorder,
                "docs");

            await foreach (var _ in searchable.SearchAsync(
                               new ReadOnlyMemory<float>(new float[] { 1f }),
                               1,
                               cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        }

        outer.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 100, null));

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal(outer.RequestId, record.RequestId);
    }

    [Fact]
    public async Task Search_ErrorPathIsRecordedAndRethrown()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var searchable = new RunesvanerVectorSearchable<TestRecord>(
            new ThrowingSearchable(),
            recorder,
            "docs");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in searchable.SearchAsync(
                               new ReadOnlyMemory<float>(new float[] { 1f }),
                               1,
                               cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("Error", record.Status);
    }

    private sealed class TestRecord
    {
        public int Id { get; set; }
    }

    private sealed class FakeSearchable : IVectorSearchable<TestRecord>
    {
        public async IAsyncEnumerable<VectorSearchResult<TestRecord>> SearchAsync<TVector>(
            TVector vector,
            int top,
            VectorSearchOptions<TestRecord>? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
            where TVector : notnull
        {
            await Task.Yield();

            for (var index = 0; index < top; index++)
            {
                yield return new VectorSearchResult<TestRecord>(
                    new TestRecord { Id = index },
                    1.0 - (index * 0.1));
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }

    private sealed class ThrowingSearchable : IVectorSearchable<TestRecord>
    {
        public async IAsyncEnumerable<VectorSearchResult<TestRecord>> SearchAsync<TVector>(
            TVector vector,
            int top,
            VectorSearchOptions<TestRecord>? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
            where TVector : notnull
        {
            await Task.Yield();

            if (top > 0)
            {
                throw new InvalidOperationException("intentional vector search failure");
            }

            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }
}