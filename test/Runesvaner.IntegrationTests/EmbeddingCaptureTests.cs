using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.IntegrationTests;

public sealed class EmbeddingCaptureTests
{
    [Fact]
    public async Task Embedding_RecordsBatchSizeDimensionsUsageAndSegment()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var generator = new RunesvanerEmbeddingGenerator(
            new FakeEmbeddingGenerator(),
            recorder,
            "test-provider");

        var embeddings = await generator.GenerateAsync(
            ["first", "second"],
            new EmbeddingGenerationOptions { ModelId = "embed-1" },
            TestContext.Current.CancellationToken);

        Assert.Equal(2, embeddings.Count);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("Embeddings", record.Operation);
        Assert.Equal("test-provider", record.Provider);
        Assert.Equal("embed-1", record.RequestModel);
        Assert.Equal(10L, record.Usage?.InputTokens);
        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.Embedding);
        Assert.Equal("2", record.Tags?["embedding.count"]);
        Assert.Equal("3", record.Tags?["embedding.dimensions"]);
        Assert.Equal("Ok", record.Status);
    }

    [Fact]
    public async Task Embedding_ErrorPathIsRecordedAndRethrown()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var generator = new RunesvanerEmbeddingGenerator(
            new ThrowingEmbeddingGenerator(),
            recorder,
            "test-provider");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateAsync(
                ["first"],
                cancellationToken: TestContext.Current.CancellationToken));

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("Error", record.Status);
        Assert.Equal("Embeddings", record.Operation);
    }

    [Fact]
    public async Task Embedding_InsideAnExistingScope_IsNotRecordedTwice()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var outer = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Rag,
            "pipeline",
            "echo-1",
            null));

        using (RunesvanerRequestContext.Begin(outer))
        {
            var generator = new RunesvanerEmbeddingGenerator(
                new FakeEmbeddingGenerator(),
                recorder,
                "test-provider");

            var embeddings = await generator.GenerateAsync(
                ["first"],
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Single(embeddings);

            outer.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }

        // The embedding call belongs to the pipeline record; a second record would double its cost.
        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));
        Assert.Equal("Rag", record.Operation);
    }

    [Fact]
    public async Task Embedding_DefaultCapturesNoContentAtAll()
    {
        // The privacy default has to survive the new parameter: an embedding batch is the caller's document set,
        // which is the most sensitive text this tool ever touches.
        var record = await EmbedAsync(
            new FakeEmbeddingGenerator(),
            content: null);

        Assert.Null(record.Content);
    }

    [Fact]
    public async Task Embedding_MetadataCaptureStoresLengthAndHashButNoText()
    {
        var record = await EmbedAsync(
            new FakeEmbeddingGenerator(),
            RunesvanerContentPolicy.For(ContentCaptureMode.Metadata));

        Assert.NotNull(record.Content);

        var content = record.Content!;

        // One capture per batch, holding the joined texts, so the length is the same quantity the token estimate
        // was measured from - two unreconcilable numbers about one call would be worse than one.
        Assert.Equal("first\nsecond".Length, content.PromptLength);
        Assert.Null(content.Prompt);
        Assert.Equal(RunesvanerContentCaptureFactory.HashHexLength, content.PromptHash?.Length);
        Assert.NotNull(content.PromptHash);

        // There is nothing to hold on the response side: an embedding is a vector, and its dimensions are a tag.
        Assert.Equal(0, content.ResponseLength);
        Assert.Null(content.Response);
    }

    [Fact]
    public async Task Embedding_FullCaptureHoldsTheJoinedBatchInOrder()
    {
        var record = await EmbedAsync(
            new FakeEmbeddingGenerator(),
            RunesvanerContentPolicy.For(ContentCaptureMode.Full),
            texts: ["alpha", "beta", "gamma"]);

        Assert.Equal("alpha\nbeta\ngamma", record.Content?.Prompt);
        Assert.Equal("alpha\nbeta\ngamma".Length, record.Content?.PromptLength);
    }

    [Fact]
    public async Task Embedding_FullCaptureStillRunsTheSecretRedactor()
    {
        // The reason Metadata mode exists is that a batch can carry credentials. Full capture must not become the
        // path that writes one into a file someone emails around.
        var record = await EmbedAsync(
            new FakeEmbeddingGenerator(),
            RunesvanerContentPolicy.For(ContentCaptureMode.Full),
            texts: ["doc with sk-proj-abcdefghijklmnop1234 inside"]);

        var prompt = record.Content?.Prompt;

        Assert.NotNull(prompt);
        Assert.DoesNotContain("sk-proj-abcdefghijklmnop1234", prompt, StringComparison.Ordinal);
        Assert.Equal("secrets-v1", record.Content?.RedactorVersion);
    }

    [Fact]
    public async Task Embedding_TruncatedCaptureSaysSoAndKeepsTheTrueLength()
    {
        var record = await EmbedAsync(
            new FakeEmbeddingGenerator(),
            new RunesvanerContentPolicy { Mode = ContentCaptureMode.Full, MaxCharacters = 5 },
            texts: ["abcdefghij", "klmnopqrst"]);

        var content = record.Content!;

        Assert.True(content.PromptTruncated);
        Assert.Equal(5, content.Prompt?.Length);

        // A truncated stored text must not silently become the reported size of the request: that number feeds
        // the cost view.
        Assert.Equal("abcdefghij\nklmnopqrst".Length, content.PromptLength);
    }

    [Fact]
    public async Task Embedding_ContentSurvivesAFailedCall()
    {
        // The batch worth reading is the one that failed - a request rejected for an oversized document or a
        // rate limit is exactly when the caller needs to know what was sent. This is why the capture happens
        // before the await rather than beside the usage record.
        var record = await EmbedAsync(
            new ThrowingEmbeddingGenerator(),
            RunesvanerContentPolicy.For(ContentCaptureMode.Full),
            texts: ["doomed document"]);

        Assert.Equal("Error", record.Status);
        Assert.Equal("doomed document", record.Content?.Prompt);
    }

    private static async Task<RunesvanerRequestRecord> EmbedAsync(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        RunesvanerContentPolicy? content,
        string[]? texts = null)
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var generator = new RunesvanerEmbeddingGenerator(
            inner,
            recorder,
            "test-provider",
            content: content);

        var inputs = texts ?? ["first", "second"];

        try
        {
            await generator.GenerateAsync(
                inputs,
                new EmbeddingGenerationOptions { ModelId = "embed-1" },
                TestContext.Current.CancellationToken);
        }
        catch (InvalidOperationException)
        {
            // The failure cases assert against the recorded record.
        }

        return Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));
    }

    private sealed class FakeEmbeddingGenerator
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var embeddings = values
                .Select(_ => new Embedding<float>(new float[] { 1f, 2f, 3f }))
                .ToArray();

            var result = new GeneratedEmbeddings<Embedding<float>>(embeddings)
            {
                Usage = new UsageDetails { InputTokenCount = 10 }
            };

            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingEmbeddingGenerator
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("intentional embedding failure");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}