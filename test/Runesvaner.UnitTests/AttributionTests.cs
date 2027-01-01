using Runesvaner;

namespace Runesvaner.UnitTests;

public sealed class AttributionTests
{
    [Fact]
    public void DecoratorTagsUseTheSameKeyRulesAsACallBag()
    {
        // docs/07 defines runesvaner.tag.* as "the remainder becomes the tag name" without qualifying which bag
        // it appears in. Only the per-call path honoured that, so an operator who set the same key on the
        // decorator got a tag literally named runesvaner.tag.ticket and a filter that never matched it.
        var attribution = RunesvanerAttribution.Resolve(
            "provider",
            null,
            new Dictionary<string, string>
            {
                ["runesvaner.tag.ticket"] = "OPS-1",
                ["runesvaner.feature"] = "summary",
                ["custom"] = "kept-verbatim",
            });

        Assert.Equal("OPS-1", attribution.Tags!["ticket"]);
        Assert.Equal("summary", attribution.Tags["feature"]);
        Assert.Equal("kept-verbatim", attribution.Tags["custom"]);
    }

    [Fact]
    public void PerCallValuesWinOverDecoratorDefaults()
    {
        var attribution = RunesvanerAttribution.Resolve(
            "provider",
            "https://default.example/v1",
            new Dictionary<string, string> { ["runesvaner.feature"] = "from-decorator" },
            new Dictionary<string, object?> { ["runesvaner.feature"] = "from-call" });

        Assert.Equal("from-call", attribution.Tags!["feature"]);
        Assert.Equal("https://default.example/v1", attribution.Endpoint);
    }

    [Fact]
    public void UnreservedPerCallKeysDoNotBecomeTags()
    {
        // Option bags carry model parameters - temperature, max tokens, a provider's routing hints. Storing any
        // of them as a tag would tie tag cardinality to whatever an SDK decides to pass through, and persist
        // values nobody chose to capture. Reserved keys are the contract.
        var attribution = RunesvanerAttribution.Resolve(
            "provider",
            null,
            defaults: null,
            new Dictionary<string, object?>
            {
                ["temperature"] = 0.7,
                ["max_output_tokens"] = 512,
                ["runesvaner.tag.trace"] = "abc",
            });

        Assert.NotNull(attribution.Tags);
        Assert.False(attribution.Tags!.ContainsKey("temperature"));
        Assert.False(attribution.Tags.ContainsKey("max_output_tokens"));
        Assert.Equal("abc", attribution.Tags["trace"]);
    }

    [Fact]
    public void EndpointNormalizationDropsQueryAndFragment()
    {
        // A query string is where an api key or a prompt payload ends up.
        Assert.Equal(
            "https://a.example/v1",
            RunesvanerAttribution.NormalizeEndpoint("https://a.example/v1/?x=1#frag"));
        Assert.Null(RunesvanerAttribution.NormalizeEndpoint("   "));
        Assert.Null(RunesvanerAttribution.NormalizeEndpoint(null));
    }

    [Fact]
    public void UnknownOptionKeysDoNotLeakIntoTags()
    {
        var options = new Dictionary<string, object?> { ["unrelated"] = "value" };

        var attribution = RunesvanerAttribution.Resolve(null, null, null, options);

        Assert.Null(attribution.Provider);
        Assert.Null(attribution.Endpoint);
        Assert.True(attribution.Tags is null || attribution.Tags.Count == 0);
    }

    [Fact]
    public void PerRequestValuesOverrideTheDefaults()
    {
        var options = new Dictionary<string, object?>
        {
            [RunesvanerAttributionKeys.Provider] = "anthropic",
            [RunesvanerAttributionKeys.Feature] = "summary",
            [RunesvanerAttributionKeys.TagPrefix + "tenant"] = "acme",
        };

        var attribution = RunesvanerAttribution.Resolve(
            "openai",
            "https://api.openai.com/v1",
            new Dictionary<string, string> { ["feature"] = "default", ["team"] = "payments" },
            options);

        Assert.Equal("anthropic", attribution.Provider);
        Assert.Equal("summary", attribution.Tags!["feature"]);
        Assert.Equal("acme", attribution.Tags!["tenant"]);
        Assert.Equal("payments", attribution.Tags!["team"]);
        Assert.Equal("https://api.openai.com/v1", attribution.Endpoint);
    }

    [Fact]
    public void EstimatorCountsWideCharactersAsOneTokenEach()
    {
        var estimator = RunesvanerCharacterTokenEstimator.Shared;

        Assert.Equal(0L, estimator.EstimateInput(""));
        Assert.Equal(1L, estimator.EstimateInput("hi"));

        // Four ASCII characters per token, rounded up.
        Assert.Equal(7L, estimator.EstimateInput("hello world, this is text"));
        Assert.Equal(12L, estimator.EstimateInput(new string('a', 45)));
        Assert.Equal(4L, estimator.EstimateInput("你好世界"));
        Assert.True(estimator.EstimateInput("你好 world") > estimator.EstimateInput("world"));
        Assert.Equal("characters-v1", estimator.Version);
    }

    [Fact]
    public void EstimatorKeepsReportedCountsAndCachesNothing()
    {
        var reported = new RunesvanerUsage(20, null, 4, 2, UsageSource.Provider);

        var complete = RunesvanerUsageEstimator.Fill(
            reported,
            "a prompt of several characters",
            "an answer",
            RunesvanerCharacterTokenEstimator.Shared);

        // Output was missing, input and cached came from the provider.
        Assert.Equal(20L, complete!.Value.InputTokens);
        Assert.Equal(3L, complete.Value.OutputTokens);
        Assert.Equal(4L, complete.Value.CachedInputTokens);
        Assert.Equal(2L, complete.Value.ReasoningTokens);
        Assert.Equal(UsageSource.Mixed, complete.Value.Source);
    }

    [Fact]
    public void EstimatorIsInertWhenNotConfigured()
    {
        var reported = new RunesvanerUsage(null, 7, null, null, UsageSource.Provider);

        Assert.Same(reported.GetType(), RunesvanerUsageEstimator.Fill(reported, "prompt", "answer", null)!.GetType());
        Assert.Equal(
            reported,
            RunesvanerUsageEstimator.Fill(reported, "prompt", "answer", null));
        Assert.Null(RunesvanerUsageEstimator.Fill(null, "prompt", "answer", null));
    }

    [Fact]
    public async Task RecorderStampsApplicationAttributionAndTheEstimatorVersion()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            ApplicationName = "checkout",
            Environment = "staging",
            Endpoint = "https://api.openai.com/v1/chat/completions?q=1",
            TokenEstimator = RunesvanerCharacterTokenEstimator.Shared,
        });

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   null,
                   "gpt-5",
                   null)))
        {
            request.RecordUsage(new RunesvanerUsage(20, 7, null, null, UsageSource.Estimated));
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal("checkout", record.Application);
        Assert.Equal("staging", record.Environment);
        Assert.Equal("https://api.openai.com/v1/chat/completions", record.Tags!["endpoint"]);
        Assert.Equal("characters-v1", record.Tags!["tokens.estimator"]);
    }

    [Fact]
    public async Task BudgetOptionsFireWithoutAnInjectedTracker()
    {
        var store = new InMemoryRunesvanerStore();
        var alerts = new List<RunesvanerBudgetAlert>();

        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            PricingTable = Table(),
            Budget = new RunesvanerBudgetOptions
            {
                RequestLimitUsd = 0.0001m,
                AlertCallback = alerts.Add,
            },
        });

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   "openai",
                   "gpt-5",
                   null)))
        {
            request.RecordUsage(new RunesvanerUsage(1_000, 1_000, null, null, UsageSource.Provider));
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_000, null));
        }

        // The thresholds live on the options, so configuring them has to be enough on its own.
        var alert = Assert.Single(alerts);
        Assert.Equal("request", alert.Scope);
    }

    private static PriceTable Table()
        => new("test", "USD", new Dictionary<string, PriceEntry>
        {
            ["openai/gpt-5"] = new("openai", "gpt-5", 1_000m, 0m, 1_000m),
        });
}
