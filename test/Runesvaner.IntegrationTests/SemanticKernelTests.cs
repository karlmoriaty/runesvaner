using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;
using Runesvaner.SemanticKernel;

namespace Runesvaner.IntegrationTests;

public sealed class SemanticKernelTests
{
    [Fact]
    public async Task NonStreaming_RecordsOneRequest()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(
            store,
            new RunesvanerOptions { Provider = "sk" });
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk");

        var response = await service.GetChatMessageContentsAsync(
            new ChatHistory(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(response);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("Chat", record.Operation);
        Assert.Equal("sk", record.Provider);
        Assert.Equal("sk-model", record.ResponseModel);
        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.Generation);
    }

    [Fact]
    public async Task NestedInExistingContext_IsNotRecordedTwice()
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
            var service = new RunesvanerChatCompletionService(
                new FakeChatCompletionService(),
                recorder,
                "sk");

            await service.GetChatMessageContentsAsync(
                new ChatHistory(),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        outer.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 100, null));

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal(outer.RequestId, record.RequestId);
        Assert.Equal("outer", record.Provider);
    }

    [Fact]
    public async Task MeaiNestedInsideExistingContext_IsNotRecordedTwice()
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
            var client = new RunesvanerChatClient(new FakeMeaiClient(), recorder);

            await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")],
                cancellationToken: TestContext.Current.CancellationToken);
        }

        outer.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 100, null));

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal(outer.RequestId, record.RequestId);
    }

    [Fact]
    public async Task Streaming_RecordsTtftAndChunkCount()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk");

        await foreach (var _ in service.GetStreamingChatMessageContentsAsync(
                           new ChatHistory(),
                           cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.NotNull(record.Stream);
        Assert.NotNull(record.Stream.TtftUs);
        Assert.Equal(2, record.Stream.ChunkCount);
        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.Ttft);
    }

    [Fact]
    public async Task ExtensionDataAttributionIsRecorded()
    {
        // The kernel's per-call bag is where a feature, a prompt version, or a tenant actually lives. Before
        // this it was unreachable through the decorator, so every SK request carried decorator-level
        // attribution and a kernel serving four features looked like one.
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Provider = "sk" });
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk");

        var settings = new PromptExecutionSettings
        {
            ModelId = "gpt-test",
            ExtensionData = new Dictionary<string, object>
            {
                ["runesvaner.feature"] = "summary",
                ["runesvaner.prompt_version"] = 7,
                ["runesvaner.tag.ticket"] = "OPS-4711",
            },
        };

        await service.GetChatMessageContentsAsync(
            new ChatHistory(),
            settings,
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("summary", record.Tags?["feature"]);

        // A non-string value is read through the same conversion the MEAI bag uses, so an int prompt version
        // is a tag rather than a silently skipped entry.
        Assert.Equal("7", record.Tags?["prompt_version"]);
        Assert.Equal("OPS-4711", record.Tags?["ticket"]);
    }

    [Fact]
    public async Task ExtensionDataServiceOverridesTheDecoratorDefault()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk",
            "https://default.example/v1/chat");

        var settings = new PromptExecutionSettings
        {
            ExtensionData = new Dictionary<string, object>
            {
                ["runesvaner.provider"] = "openai",
                ["runesvaner.endpoint"] = "https://other.example/v1/chat?api-key=secret",
            },
        };

        await service.GetChatMessageContentsAsync(
            new ChatHistory(),
            settings,
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.Equal("openai", record.Provider);

        // The query is dropped on this path too: an endpoint that carries a key must not reach storage.
        Assert.Equal("https://other.example/v1/chat", record.Tags?["endpoint"]);
    }

    [Fact]
    public async Task ExtensionDataTenantAndUserAreStoredAsSaltedHashes()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(
            store,
            new RunesvanerOptions { IdentificationSalt = "attribution-salt" });
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk");

        var settings = new PromptExecutionSettings
        {
            ExtensionData = new Dictionary<string, object>
            {
                ["runesvaner.tenant"] = "acme-corp",
                ["runesvaner.user"] = "user-4711",
            },
        };

        await service.GetChatMessageContentsAsync(
            new ChatHistory(),
            settings,
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        Assert.NotNull(record.TenantHash);
        Assert.NotNull(record.UserHash);

        // The documented truncated width: long enough to group by, short enough that a capture cannot name a
        // customer on its own.
        Assert.Equal(16, record.TenantHash!.Length);
        Assert.Equal(16, record.UserHash!.Length);

        // The reserved keys are replaced by those columns, so no tag may carry the raw identifiers - and Tags is
        // null rather than empty here, because stripping them left nothing else worth storing. Reading this as
        // "the bag was ignored" would be the mistake, which is why the hashes above are the assertion.
        if (record.Tags is { } tags)
        {
            Assert.DoesNotContain("acme-corp", string.Join("|", tags.Values), System.StringComparison.Ordinal);
            Assert.DoesNotContain("user-4711", string.Join("|", tags.Values), System.StringComparison.Ordinal);
            Assert.DoesNotContain(
                string.Join("|", tags.Keys),
                "runesvaner.",
                System.StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StreamingReadsTheSameBag()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk");

        var settings = new PromptExecutionSettings
        {
            ExtensionData = new Dictionary<string, object> { ["runesvaner.feature"] = "stream-feature" },
        };

        await foreach (var content in service.GetStreamingChatMessageContentsAsync(
            new ChatHistory(),
            settings,
            cancellationToken: TestContext.Current.CancellationToken))
        {
            Assert.NotNull(content);
        }

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        // Both paths build one RunesvanerRequestInfo, so attribution cannot depend on which one a caller used.
        Assert.Equal("stream-feature", record.Tags?["feature"]);
    }

    [Fact]
    public async Task SaltedTenantHashesGroupAndSeparateAsIntended()
    {
        // The only reason to hash these at all is that the same tenant must match across records while a
        // different tenant must not, under a salt the capture owner holds and an emailed file does not carry.
        // One store per call: three requests sharing a timestamp make "the newest record" an ambiguous read, and
        // an ambiguous read is how a check like this one passes for the wrong reason.
        async Task<string?> TenantHashAsync(string tenant)
        {
            var store = new InMemoryRunesvanerStore();
            var recorder = new RunesvanerRecorder(
                store,
                new RunesvanerOptions { IdentificationSalt = "grouping-salt" });
            var service = new RunesvanerChatCompletionService(
                new FakeChatCompletionService(),
                recorder,
                "sk");

            var settings = new PromptExecutionSettings
            {
                ExtensionData = new Dictionary<string, object> { ["runesvaner.tenant"] = tenant },
            };

            await service.GetChatMessageContentsAsync(
                new ChatHistory(),
                settings,
                cancellationToken: TestContext.Current.CancellationToken);

            return Assert.Single(await store.ReadRequestsAsync(
                null,
                10,
                TestContext.Current.CancellationToken)).TenantHash;
        }

        Assert.NotNull(await TenantHashAsync("acme"));
        Assert.Equal(await TenantHashAsync("acme"), await TenantHashAsync("acme"));
        Assert.NotEqual(await TenantHashAsync("acme"), await TenantHashAsync("globex"));
    }

    [Fact]
    public async Task SaltedHashesDifferPerSaltSoAnEmittedCaptureCannotBeReidentified()
    {
        // docs/09 §3.2's point is that a capture alone cannot name a customer. Same tenant under a different salt
        // has to be a different value, otherwise the salt is decoration and the file is still an identifier.
        async Task<string?> HashWith(string salt)
        {
            var store = new InMemoryRunesvanerStore();
            var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { IdentificationSalt = salt });
            var service = new RunesvanerChatCompletionService(
                new FakeChatCompletionService(),
                recorder,
                "sk");

            var settings = new PromptExecutionSettings
            {
                ExtensionData = new Dictionary<string, object> { ["runesvaner.user"] = "user-4711" },
            };

            await service.GetChatMessageContentsAsync(
                new ChatHistory(),
                settings,
                cancellationToken: TestContext.Current.CancellationToken);

            return Assert.Single(await store.ReadRequestsAsync(
                null,
                10,
                TestContext.Current.CancellationToken)).UserHash;
        }

        Assert.NotNull(await HashWith("salt-a"));
        Assert.NotEqual(await HashWith("salt-a"), await HashWith("salt-b"));
    }

    [Fact]
    public async Task AbsentOrEmptyBagKeepsDecoratorAttribution()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var service = new RunesvanerChatCompletionService(
            new FakeChatCompletionService(),
            recorder,
            "sk",
            tags: new Dictionary<string, string> { ["feature"] = "decorator" });

        await service.GetChatMessageContentsAsync(
            new ChatHistory(),
            new PromptExecutionSettings(),
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken));

        // An empty bag must not replace anything - it is the ordinary case, and reading it must stay free.
        Assert.Equal("decorator", record.Tags?["feature"]);
        Assert.Equal("sk", record.Provider);
    }

    private sealed class FakeChatCompletionService : IChatCompletionService
    {
        public IReadOnlyDictionary<string, object?> Attributes { get; } =
            new Dictionary<string, object?>();

        public Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ChatMessageContent>>(
            [
                new ChatMessageContent(AuthorRole.Assistant, "hello")
                {
                    ModelId = "sk-model"
                }
            ]);

        public async IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new StreamingChatMessageContent(AuthorRole.Assistant, "hel");
            yield return new StreamingChatMessageContent(AuthorRole.Assistant, "lo");
        }
    }

    private sealed class FakeMeaiClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(
                new ChatMessage(ChatRole.Assistant, "meai")));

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