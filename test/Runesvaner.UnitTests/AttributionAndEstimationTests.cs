using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.UnitTests;

public sealed class AttributionAndEstimationTests
{
    [Fact]
    public async Task ChatClientRecordsProviderEndpointAndTags()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            PricingTable = Table(),
            ApplicationName = "checkout",
            Environment = "staging",
        });

        var client = new RunesvanerChatClient(
            new EchoChatClient(),
            recorder,
            provider: "openai",
            endpoint: "https://api.openai.com/v1/chat/completions?api-key=sk-secret",
            tags: new Dictionary<string, string> { ["team"] = "payments" });

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            new ChatOptions
            {
                ModelId = "gpt-5",
                AdditionalProperties = [],
            },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal("openai", record.Provider);
        // Application and environment are record columns, not tags.
        Assert.Equal("checkout", record.Application);
        Assert.Equal("staging", record.Environment);
        Assert.Equal("payments", record.Tags!["team"]);

        // The query string carries credentials, so only the addressed resource may be stored.
        Assert.Equal("https://api.openai.com/v1/chat/completions", record.Tags!["endpoint"]);
        Assert.DoesNotContain("sk-secret", RecordJson(record), StringComparison.Ordinal);

        // A provider name is what lets the price table match at all.
        Assert.Equal(CostStatus.Known, record.Cost?.Status);
    }

    [Fact]
    public async Task PerRequestAttributionOverridesTheDecorator()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { PricingTable = Table() });

        var client = new RunesvanerChatClient(new EchoChatClient(), recorder, provider: "openai");

        var options = new ChatOptions
        {
            ModelId = "gpt-5",
            AdditionalProperties = [],
        };
        options.AdditionalProperties[RunesvanerAttributionKeys.Provider] = "anthropic";
        options.AdditionalProperties[RunesvanerAttributionKeys.Feature] = "summary";
        options.AdditionalProperties[RunesvanerAttributionKeys.PromptVersion] = "v12";
        options.AdditionalProperties[RunesvanerAttributionKeys.TagPrefix + "tenant"] = "acme";
        options.AdditionalProperties[RunesvanerAttributionKeys.Endpoint] = "https://other.example/v1?x=1";

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            options,
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal("anthropic", record.Provider);
        Assert.Equal("summary", record.Tags!["feature"]);
        Assert.Equal("v12", record.Tags!["prompt_version"]);
        Assert.Equal("acme", record.Tags!["tenant"]);
        Assert.Equal("https://other.example/v1", record.Tags!["endpoint"]);
    }

    [Fact]
    public async Task FeatureTagRoutesSpendIntoTheBudgetTracker()
    {
        var store = new InMemoryRunesvanerStore();
        var alerts = new List<RunesvanerBudgetAlert>();

        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            PricingTable = Table(),
            Budget = new RunesvanerBudgetOptions
            {
                // One million tokens at the test rate is a few USD, so any tiny limit trips.
                FeatureLimitUsd = 0.0001m,
                AlertCallback = alerts.Add,
            },
        });

        var client = new RunesvanerChatClient(new EchoChatClient(), recorder, provider: "openai");

        var options = new ChatOptions { ModelId = "gpt-5", AdditionalProperties = [] };
        options.AdditionalProperties![RunesvanerAttributionKeys.Feature] = "summary";

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            options,
            TestContext.Current.CancellationToken);

        // Without a feature tag the tracker had no key to group by, so no per-feature alert was possible.
        var alert = Assert.Single(alerts);
        Assert.Equal("feature", alert.Scope);
        Assert.Equal("summary", alert.Key);
    }

    [Fact]
    public async Task EstimatorFillsMissingCountsAndMarksThem()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            PricingTable = Table(),
            TokenEstimator = RunesvanerCharacterTokenEstimator.Shared,
        });

        var client = new RunesvanerChatClient(
            new PartialUsageChatClient(),
            recorder,
            provider: "openai",
            estimator: RunesvanerCharacterTokenEstimator.Shared);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "a prompt of several characters")],
            new ChatOptions { ModelId = "gpt-5" },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        // "a prompt of several characters" is 30 ASCII characters, so seven tokens at four each.
        Assert.Equal(8L, record.Usage?.InputTokens);
        Assert.Equal(7, record.Usage?.OutputTokens);
        Assert.Equal(UsageSource.Mixed, record.Usage?.Source);
        Assert.Equal("characters-v1", record.Tags!["tokens.estimator"]);
        Assert.Equal(CostStatus.Known, record.Cost?.Status);
    }

    /// <summary>Estimation is configured once on the options, not on every decorator call site.</summary>
    [Fact]
    public async Task OptionsSupplyTheEstimatorThroughTheBuilder()
    {
        var directory = Path.Combine(Path.GetTempPath(), "runesvaner-estimator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            using var provider = new ServiceCollection()
                .AddRunesvaner(options =>
                {
                    options.StorageMode = StorageMode.Jsonl;
                    options.StoragePath = directory;
                    options.Provider = "openai";
                    options.PricingTable = Table();
                    options.TokenEstimator = RunesvanerCharacterTokenEstimator.Shared;
                })
                .BuildServiceProvider();

            var client = new ChatClientBuilder(new PartialUsageChatClient()).UseRunesvaner().Build(provider);

            await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "a prompt of several characters")],
                new ChatOptions { ModelId = "gpt-5" },
                TestContext.Current.CancellationToken);

            await provider.GetRequiredService<IRunesvanerRecorder>()
                .FlushAsync(TestContext.Current.CancellationToken);

            var records = await provider.GetRequiredService<IRunesvanerQueryStore>()
                .ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken);

            var record = Assert.Single(records);
            Assert.Equal(UsageSource.Mixed, record.Usage?.Source);
            Assert.Equal("openai", record.Provider);
            Assert.Equal(CostStatus.Known, record.Cost?.Status);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WithoutAnEstimatorPartialUsageStaysPartial()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { PricingTable = Table() });

        var client = new RunesvanerChatClient(new PartialUsageChatClient(), recorder, provider: "openai");

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "a prompt of several characters")],
            new ChatOptions { ModelId = "gpt-5" },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Null(record.Usage?.InputTokens);
        Assert.Equal(UsageSource.Provider, record.Usage?.Source);
        Assert.Equal(CostStatus.Partial, record.Cost?.Status);
        if (record.Tags is { } tags)
        {
            Assert.DoesNotContain("tokens.estimator", tags.Keys);
        }
    }

    [Fact]
    public async Task EstimatorDoesNotStorePromptTextWhenCaptureIsOff()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            PricingTable = Table(),
            TokenEstimator = RunesvanerCharacterTokenEstimator.Shared,
        });

        var client = new RunesvanerChatClient(new EchoChatClient(), recorder, provider: "openai");

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "confidential account number 4242")],
            new ChatOptions { ModelId = "gpt-5" },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Null(record.Content);
        Assert.DoesNotContain("4242", RecordJson(record), StringComparison.Ordinal);
    }

    private static string RecordJson(RunesvanerRequestRecord record)
        => System.Text.Json.JsonSerializer.Serialize(record, RunesvanerJsonContext.Default.RunesvanerRequestRecord);

    private static PriceTable Table()
        => new("test", "USD", new Dictionary<string, PriceEntry>
        {
            ["openai/gpt-5"] = new("openai", "gpt-5", 1_000_000m, 0m, 1_000_000m),
            ["anthropic/gpt-5"] = new("anthropic", "gpt-5", 1_000_000m, 0m, 1_000_000m),
        });

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "reply"))
            {
                ModelId = options?.ModelId,
                Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 7 },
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

    /// <summary>Reports only the completion side, the common shape for older streaming protocols.</summary>
    private sealed class PartialUsageChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "reply"))
            {
                ModelId = options?.ModelId,
                Usage = new UsageDetails { OutputTokenCount = 7 },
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
