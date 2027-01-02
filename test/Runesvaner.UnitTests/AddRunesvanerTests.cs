using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

public sealed class AddRunesvanerTests
{
    [Fact]
    public void AddRunesvaner_Jsonl_RegistersBackgroundStoreRecorderAndQueryStore()
    {
        var directory = CreateDirectory();

        try
        {
            using var provider = new ServiceCollection()
                .AddRunesvaner(options =>
                {
                    options.StorageMode = StorageMode.Jsonl;
                    options.StoragePath = directory;
                })
                .BuildServiceProvider();

            Assert.IsType<RunesvanerBackgroundStore>(provider.GetRequiredService<IRunesvanerStore>());
            Assert.IsType<JsonlRunesvanerQueryStore>(provider.GetRequiredService<IRunesvanerQueryStore>());
            Assert.Same(
                provider.GetRequiredService<IRunesvanerRecorder>(),
                provider.GetRequiredService<IRunesvanerRecorder>());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AddRunesvaner_CanDisableBackgroundWriter()
    {
        var directory = CreateDirectory();

        try
        {
            using var provider = new ServiceCollection()
                .AddRunesvaner(options =>
                {
                    options.EnableBackgroundWriter = false;
                    options.StorageMode = StorageMode.Jsonl;
                    options.StoragePath = directory;
                })
                .BuildServiceProvider();

            Assert.IsType<JsonlRunesvanerStore>(provider.GetRequiredService<IRunesvanerStore>());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AddRunesvaner_Sqlite_KeepsQueryStoreOnRawConnection()
    {
        var directory = CreateDirectory();
        var provider = new ServiceCollection()
            .AddRunesvaner(options =>
            {
                options.StorageMode = StorageMode.Sqlite;
                options.StoragePath = directory;
            })
            .BuildServiceProvider();

        try
        {
            Assert.IsType<RunesvanerBackgroundStore>(provider.GetRequiredService<IRunesvanerStore>());
            Assert.IsType<SqliteRunesvanerStore>(provider.GetRequiredService<IRunesvanerQueryStore>());
            Assert.True(File.Exists(Path.Combine(directory, RunesvanerServiceCollectionExtensions.SqliteFileName)));
        }
        finally
        {
            provider.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AddRunesvaner_Memory_ProvidesWorkingRecorderAndQueryStore()
    {
        using var provider = new ServiceCollection()
            .AddRunesvaner(options => options.StorageMode = StorageMode.Memory)
            .BuildServiceProvider();

        var recorder = provider.GetRequiredService<IRunesvanerRecorder>();

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   "test",
                   "echo-1",
                   null)))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 100, null));
        }

        await recorder.FlushAsync(TestContext.Current.CancellationToken);

        var records = await provider
            .GetRequiredService<IRunesvanerQueryStore>()
            .ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken);

        Assert.Single(records);
    }

    [Fact]
    public async Task UseRunesvaner_ResolvesRecorderFromServices()
    {
        var directory = CreateDirectory();
        var provider = new ServiceCollection()
            .AddRunesvaner(options =>
            {
                options.ApplicationName = "add-runesvaner-test";
                options.Provider = "test";
                options.StorageMode = StorageMode.Jsonl;
                options.StoragePath = directory;
            })
            .BuildServiceProvider();

        try
        {
            var client = new ChatClientBuilder(new EchoChatClient())
                .UseRunesvaner()
                .Build(provider);

            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hello")],
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal("echo", response.Text);

            await provider
                .GetRequiredService<IRunesvanerRecorder>()
                .FlushAsync(TestContext.Current.CancellationToken);

            Assert.Single(JsonlRunesvanerStore.ReadAll(directory));
            Assert.Equal(
                "add-runesvaner-test",
                provider.GetRequiredService<RunesvanerOptions>().ApplicationName);
        }
        finally
        {
            provider.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AddRunesvaner_RejectsMissingStoragePath()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() =>
            services.AddRunesvaner(options =>
            {
                options.StorageMode = StorageMode.Jsonl;
                options.StoragePath = "  ";
            }));
    }

    [Fact]
    public async Task StoreFactoryReplacesTheBuiltInBackends()
    {
        var capture = new CapturingStore();

        using var provider = new ServiceCollection()
            .AddRunesvaner(options =>
            {
                // A factory-supplied store is the point of the seam: no StorageMode, no data directory, and
                // no fork of the library to attach a backend the project does not ship.
                options.StoreFactory = _ => capture;
            })
            .BuildServiceProvider();

        var recorder = provider.GetRequiredService<IRunesvanerRecorder>();
        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   "custom",
                   "model-1",
                   null)))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }

        await recorder.FlushAsync(TestContext.Current.CancellationToken);

        var stored = Assert.Single(capture.Written);
        Assert.Equal("model-1", stored.RequestModel);

        // Reads follow the same object, so Studio and the CLI see what was just written.
        Assert.Same(capture, provider.GetRequiredService<IRunesvanerQueryStore>());
    }

    [Fact]
    public async Task QueryStoreFactoryOverridesAStoreThatCannotAnswerQueries()
    {
        var writes = new WriteOnlyStore();
        var reads = new CapturingStore();

        using var provider = new ServiceCollection()
            .AddRunesvaner(options =>
            {
                options.StoreFactory = _ => writes;
                options.QueryStoreFactory = _ => reads;
            })
            .BuildServiceProvider();

        var recorder = provider.GetRequiredService<IRunesvanerRecorder>();
        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   "custom",
                   "model-1",
                   null)))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }

        await recorder.FlushAsync(TestContext.Current.CancellationToken);

        // Separate read and write objects are legitimate; each side has to go where the operator pointed it.
        Assert.Single(writes.Written);
        Assert.Empty(reads.Written);
        Assert.Same(reads, provider.GetRequiredService<IRunesvanerQueryStore>());
    }

    [Fact]
    public void AStoreThatCannotAnswerQueriesMustSayHowReadsWork()
    {
        using var provider = new ServiceCollection()
            .AddRunesvaner(options => options.StoreFactory = _ => new WriteOnlyStore())
            .BuildServiceProvider();

        // Falling back to a file reader here would read a different capture than the one being written, which
        // is worse than failing at startup.
        var error = Assert.Throws<InvalidDataException>(
            () => provider.GetRequiredService<IRunesvanerQueryStore>());
        Assert.Contains("QueryStoreFactory", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACustomStoreDoesNotRequireAStoragePath()
    {
        using var provider = new ServiceCollection()
            .AddRunesvaner(options =>
            {
                options.StoreFactory = _ => new CapturingStore();
                options.StoragePath = "  ";
            })
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IRunesvanerRecorder>());
    }

    [Fact]
    public void AFactoryReturningNullIsRejected()
    {
        using var provider = new ServiceCollection()
            .AddRunesvaner(options => options.StoreFactory = _ => null!)
            .BuildServiceProvider();

        Assert.Throws<InvalidDataException>(() => provider.GetRequiredService<IRunesvanerStore>());
    }

    /// <summary>A backend that persists but cannot answer queries, the common shape for a write-only sink.</summary>
    [Fact]
    public async Task AddRunesvaner_EmbeddingBuilderAppliesTheConfiguredCaptureMode()
    {
        // The generator can be constructed with a policy directly, but almost nobody does that - applications call
        // AddRunesvaner once and build the generator from the container. If the configured mode stopped at the chat
        // client, an operator who set Metadata would find prompts described and document batches described as
        // nothing, and the gap would look like the embedding call had no input.
        using var provider = new ServiceCollection()
            .AddRunesvaner(options =>
            {
                options.StorageMode = StorageMode.Memory;
                options.ContentCapture = ContentCaptureMode.Metadata;
                options.Provider = "embed-provider";
            })
            .BuildServiceProvider();

        var generator = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new ThreeVectorGenerator())
            .UseRunesvaner()
            .Build(provider);

        await generator.GenerateAsync(
            ["first", "second"],
            cancellationToken: TestContext.Current.CancellationToken);

        await provider
            .GetRequiredService<IRunesvanerRecorder>()
            .FlushAsync(TestContext.Current.CancellationToken);

        var record = Assert.Single(await provider
            .GetRequiredService<IRunesvanerQueryStore>()
            .ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal("Embeddings", record.Operation);
        Assert.Equal("first\nsecond".Length, record.Content?.PromptLength);

        // Metadata means the numbers are stored and the documents are not.
        Assert.Null(record.Content?.Prompt);
        Assert.NotNull(record.Content?.PromptHash);
    }

    private sealed class ThreeVectorGenerator
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                [.. values.Select(_ => new Embedding<float>(new float[] { 0.5f, 0.5f }))]));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class WriteOnlyStore : IRunesvanerStore
    {
        public List<RunesvanerRequestRecord> Written { get; } = [];

        public ValueTask WriteAsync(RunesvanerRequestRecord record, CancellationToken cancellationToken = default)
        {
            Written.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class CapturingStore : IRunesvanerStore, IRunesvanerQueryStore
    {
        private readonly List<RunesvanerRequestRecord> _records = [];

        public IReadOnlyList<RunesvanerRequestRecord> Written => _records;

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
            => new(_records.ToArray());

        public ValueTask<RunesvanerRequestRecord?> GetRequestAsync(
            string requestId,
            CancellationToken cancellationToken = default)
            => new(_records.FirstOrDefault(record => record.RequestId == requestId));

        public ValueTask<IReadOnlyList<RunesvanerSessionSummary>> ReadSessionsAsync(
            CancellationToken cancellationToken = default)
            => new(RunesvanerSessionAggregator.Aggregate(_records));
    }

    [Fact]
    public void AddRunesvaner_RefusesAnAllowlistThatNamesADenylistedHeader()
    {
        // docs/09-security-privacy.md §3.3 keeps the denylist absolute, so the refusal has to be loud: a
        // configuration that silently drops Authorization would leave an operator diagnosing an empty column
        // while believing they had collected it.
        var directory = CreateDirectory();

        try
        {
            var failure = Assert.Throws<InvalidOperationException>(
                () => new ServiceCollection()
                    .AddRunesvaner(options =>
                    {
                        options.StorageMode = StorageMode.Jsonl;
                        options.StoragePath = directory;
                        options.CollectResponseHeaders = ["x-ratelimit-remaining", "Authorization"];
                    })
                    .BuildServiceProvider());

            Assert.Contains("Authorization", failure.Message, StringComparison.Ordinal);
            Assert.Contains("denylist", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AddRunesvaner_AcceptsAnOrdinaryHeaderAllowlist()
    {
        var directory = CreateDirectory();

        try
        {
            using var provider = new ServiceCollection()
                .AddRunesvaner(options =>
                {
                    options.StorageMode = StorageMode.Jsonl;
                    options.StoragePath = directory;
                    options.CollectRequestHeaders = ["x-app-trace"];
                    options.CollectResponseHeaders = ["x-ratelimit-remaining", "retry-after"];
                })
                .BuildServiceProvider();

            Assert.NotNull(provider.GetRequiredService<IRunesvanerRecorder>());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(-1, 8)]
    [InlineData(8, 0)]
    [InlineData(8, -3)]
    public void AddRunesvaner_RefusesAbsurdHeaderLimits(int maxHeaders, int maxLength)
    {
        var directory = CreateDirectory();

        try
        {
            Assert.Throws<InvalidOperationException>(
                () => new ServiceCollection()
                    .AddRunesvaner(options =>
                    {
                        options.StorageMode = StorageMode.Jsonl;
                        options.StoragePath = directory;
                        options.MaxCapturedHeaders = maxHeaders;
                        options.MaxHeaderValueLength = maxLength;
                    })
                    .BuildServiceProvider());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-add-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "echo"))
            {
                ModelId = "echo-1",
                Usage = new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 }
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}