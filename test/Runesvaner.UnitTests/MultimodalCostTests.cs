using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenTelemetry;
using System.Diagnostics.Metrics;
using OpenTelemetry.Metrics;
using Runesvaner;
using Runesvaner.Exporters.OpenTelemetry;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.UnitTests;

public sealed class MultimodalCostTests
{
    [Fact]
    public void ImageTokensArePricedPerMillion()
    {
        var entry = Entry(modal: new RunesvanerModalPricing(ImagePerMillion: 2.0m));

        var cost = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(ImageTokens: 1_000_000, ImageUnit: RunesvanerUnit.Tokens)),
            entry,
            "v1");

        Assert.Equal(2.0m, cost.Modal?.Image);
        Assert.Equal(CostStatus.Known, cost.Status);
        Assert.Equal(2.004m, cost.Total);
    }

    [Fact]
    public void ImagesArePricedPerImageWhenTheUnitSaysSo()
    {
        var entry = Entry(modal: new RunesvanerModalPricing(PricePerImage: 0.04m));

        var cost = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(ImageCount: 3, ImageUnit: RunesvanerUnit.Images)),
            entry,
            "v1");

        Assert.Equal(0.12m, cost.Modal?.Image);
    }

    [Fact]
    public void AudioIsPricedPerSecondOrPerToken()
    {
        var perSecond = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(AudioSeconds: 30, AudioUnit: RunesvanerUnit.Seconds)),
            Entry(modal: new RunesvanerModalPricing(PricePerSecond: 0.006m)),
            "v1");
        Assert.Equal(0.18m, perSecond.Modal?.Audio);

        var perToken = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(AudioTokens: 500_000, AudioUnit: RunesvanerUnit.Tokens)),
            Entry(modal: new RunesvanerModalPricing(AudioPerMillion: 6.0m)),
            "v1");
        Assert.Equal(3.0m, perToken.Modal?.Audio);
    }

    [Fact]
    public void CharactersArePricedByThierOwnRate()
    {
        var cost = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(Characters: 1_000, AudioUnit: RunesvanerUnit.Unknown)),
            Entry(modal: new RunesvanerModalPricing(PricePerCharacter: 0.000015m)),
            "v1");

        Assert.Equal(0.015m, cost.Modal?.Characters);
    }

    [Fact]
    public void AQuantityWhoseUnitCannotBeUnifiedIsLeftUnpriced()
    {
        // The entry only knows image tokens; the call reported whole images. Converting that by
        // assumption is what docs/14-hidden-requirements.md H-18 warns about.
        var cost = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(ImageCount: 3, ImageUnit: RunesvanerUnit.Images)),
            Entry(modal: new RunesvanerModalPricing(ImagePerMillion: 2.0m)),
            "v1");

        Assert.Null(cost.Modal?.Image);
        Assert.Equal(CostStatus.Partial, cost.Status);

        // Partial must still carry the text spend, and must not pretend the image was free.
        Assert.Equal(0.004m, cost.Total);
    }

    [Fact]
    public void AReportedQuantityWithNoRateAtAllIsUnpriced()
    {
        var cost = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(AudioSeconds: 120, AudioUnit: RunesvanerUnit.Seconds)),
            Entry(),
            "v1");

        Assert.Null(cost.Modal?.Audio);
        Assert.Equal(CostStatus.Partial, cost.Status);
        Assert.Equal(0.004m, cost.Total);
    }

    [Fact]
    public void MultimodalTextWithoutAnyQuantityLeavesTheLedgerUnchanged()
    {
        var cost = RunesvanerCostEngine.Calculate(Usage(), Entry(modal: new RunesvanerModalPricing(PricePerImage: 1m)), "v1");

        Assert.Null(cost.Modal);
        Assert.Equal(CostStatus.Known, cost.Status);
        Assert.Equal(0.004m, cost.Total);
    }

    [Fact]
    public void BatchDiscountAppliesAcrossMultimodalItems()
    {
        var entry = Entry(batchDiscount: 0.5m, modal: new RunesvanerModalPricing(ImagePerMillion: 2.0m));

        var cost = RunesvanerCostEngine.Calculate(
            Usage(modal: new RunesvanerModalUsage(ImageTokens: 1_000_000, ImageUnit: RunesvanerUnit.Tokens)),
            entry,
            "v1");

        // (0.004 text + 2.0 image) * 0.5
        Assert.Equal(1.002m, cost.Total);
    }

    [Fact]
    public void ReasoningWithoutARateIsNotSilentlyFree()
    {
        // ReasoningIncludedInOutput is false and ReasoningPerMillion is absent: the old code multiplied by
        // zero, which reported a cost that a provider bill will not agree with.
        var entry = Entry(reasoningIncludedInOutput: false);

        var cost = RunesvanerCostEngine.Calculate(
            Usage(new RunesvanerUsage(1_000, 500, null, 100, UsageSource.Provider)),
            entry,
            "v1");

        Assert.Null(cost.Reasoning);
        Assert.Equal(CostStatus.Partial, cost.Status);
    }

    [Fact]
    public void ModalUsageSurvivesTheJsonRoundTrip()
    {
        var record = Record(new RunesvanerUsage(
            1_000,
            200,
            null,
            null,
            UsageSource.Provider,
            new RunesvanerModalUsage(ImageTokens: 400, ImageUnit: RunesvanerUnit.Tokens, AudioSeconds: 12, AudioUnit: RunesvanerUnit.Seconds)));

        var json = JsonSerializer.Serialize(record, RunesvanerJsonContext.Default.RunesvanerRequestRecord);
        var read = JsonSerializer.Deserialize<RunesvanerRequestRecord>(json, RunesvanerJsonContext.Default.RunesvanerRequestRecord);

        Assert.Equal(400L, read!.Usage?.Modal.ImageTokens);
        Assert.Equal(RunesvanerUnit.Tokens, read.Usage?.Modal.ImageUnit);
        Assert.Equal(12L, read.Usage?.Modal.AudioSeconds);
        Assert.Equal(RunesvanerUnit.Seconds, read.Usage?.Modal.AudioUnit);
    }

    [Fact]
    public void RecordsWrittenBeforeMultimodalUsageStillRead()
    {
        // A file captured before the modal field existed: the node is absent rather than null, and the
        // stored payload uses the PascalCase names of the source-generated context.
        var json = JsonSerializer.Serialize(
            Record(new RunesvanerUsage(
                10,
                5,
                null,
                null,
                UsageSource.Provider,
                new RunesvanerModalUsage(ImageTokens: 400, ImageUnit: RunesvanerUnit.Tokens))),
            RunesvanerJsonContext.Default.RunesvanerRequestRecord);

        var stripped = StripModalNode(json);

        var record = JsonSerializer.Deserialize<RunesvanerRequestRecord>(
            stripped,
            RunesvanerJsonContext.Default.RunesvanerRequestRecord);

        Assert.Equal(10L, record?.Usage?.InputTokens);
        Assert.Equal(UsageSource.Provider, record?.Usage?.Source);

        // Absent quantities read back as unknown units and stay out of the ledger.
        Assert.Null(record!.Usage?.Modal.ImageTokens);
        Assert.Equal(RunesvanerUnit.Unknown, record.Usage?.Modal.ImageUnit);
    }

    /// <summary>
    /// Removes the modal node from a stored payload. The property name is looked up case-insensitively
    /// because the storage context writes PascalCase while the Studio API serializes camelCase.
    /// </summary>
    private static string StripModalNode(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();

        foreach (var pair in root)
        {
            if (string.Equals(pair.Key, "usage", StringComparison.OrdinalIgnoreCase) && pair.Value is JsonObject usage)
            {
                foreach (var name in usage.ToArray().Select(entry => entry.Key))
                {
                    if (string.Equals(name, "modal", StringComparison.OrdinalIgnoreCase))
                    {
                        usage.Remove(name);
                    }
                }
            }
        }

        return root.ToJsonString();
    }

    [Fact]
    public void ExtractorReadsEachUnitFromTheKeyThatCarriesIt()
    {
        var counts = new Dictionary<string, long>
        {
            ["image_tokens"] = 800,
            ["audio_input_tokens"] = 300,
            ["audio_output_tokens"] = 200,
            ["audio_duration_seconds"] = 45,
            ["characters"] = 900,
        };

        var modal = RunesvanerMultimodalUsage.Extract(counts);

        Assert.Equal(800L, modal.ImageTokens);
        Assert.Equal(RunesvanerUnit.Tokens, modal.ImageUnit);
        Assert.Equal(500L, modal.AudioTokens);
        Assert.Equal(RunesvanerUnit.Tokens, modal.AudioUnit);
        Assert.Equal(45L, modal.AudioSeconds);
        Assert.Equal(900L, modal.Characters);
    }

    [Fact]
    public void ExtractorModesControlWhatIsRead()
    {
        var counts = new Dictionary<string, long> { ["image_count"] = 2 };

        Assert.Equal(default, RunesvanerMultimodalUsage.Extract(counts, MultimodalUsageMode.None));

        var images = RunesvanerMultimodalUsage.Extract(counts);
        Assert.Equal(2L, images.ImageCount);
        Assert.Equal(RunesvanerUnit.Images, images.ImageUnit);

        // Typed audio counts are only consulted in the experimental mode.
        var typed = RunesvanerMultimodalUsage.Extract(
            counts,
            MultimodalUsageMode.ExperimentalTypedCounts,
            inputAudioTokens: 60,
            outputAudioTokens: 40);
        Assert.Equal(100L, typed.AudioTokens);
        Assert.Equal(RunesvanerUnit.Images, typed.ImageUnit);
    }

    [Fact]
    public void EstimationKeepsTheMultimodalQuantity()
    {
        var reported = new RunesvanerUsage(
            null,
            10,
            null,
            null,
            UsageSource.Provider,
            new RunesvanerModalUsage(ImageTokens: 500, ImageUnit: RunesvanerUnit.Tokens));

        var filled = RunesvanerUsageEstimator.Fill(reported, "a prompt", "an answer", RunesvanerCharacterTokenEstimator.Shared);

        Assert.Equal(RunesvanerUnit.Tokens, filled?.Modal.ImageUnit);
        Assert.Equal(500L, filled?.Modal.ImageTokens);
        Assert.Equal(UsageSource.Mixed, filled?.Source);
    }

    [Fact]
    public async Task ChatClientMapsMultimodalCountsFromTheStableExtensionPoint()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var client = new RunesvanerChatClient(new MultimodalChatClient(), recorder, provider: "openai");

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "describe this image")],
            new ChatOptions { ModelId = "gpt-5" },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal(640L, record.Usage?.Modal.ImageTokens);
        Assert.Equal(RunesvanerUnit.Tokens, record.Usage?.Modal.ImageUnit);
        Assert.Equal(150L, record.Usage?.Modal.AudioTokens);

        // Seconds are a second meter of the same modality: the model records both, so the price entry
        // decides which one it charges for (docs/14-hidden-requirements.md H-18).
        Assert.Equal(30L, record.Usage?.Modal.AudioSeconds);
    }

    [Fact]
    public async Task ExporterCarriesMultimodalQuantitiesAndUnits()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        Activity? captured = null;

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity,
        };
        ActivitySource.AddActivityListener(listener);

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));

        exporter.Export(Record(new RunesvanerUsage(
            1_000,
            500,
            null,
            null,
            UsageSource.Provider,
            new RunesvanerModalUsage(
                ImageTokens: 640,
                ImageUnit: RunesvanerUnit.Tokens,
                AudioSeconds: 30,
                AudioUnit: RunesvanerUnit.Seconds))));

        var tags = captured!.TagObjects.ToDictionary(pair => pair.Key, pair => pair.Value);

        Assert.Equal(640L, tags["runesvaner.usage.image_tokens"]);
        Assert.Equal("tokens", tags["runesvaner.usage.image_unit"]);
        Assert.Equal(30L, tags["runesvaner.usage.audio_seconds"]);
        Assert.Equal("seconds", tags["runesvaner.usage.audio_unit"]);

        // The priced items must be visible too, otherwise a partial multimodal ledger cannot be read.
        Assert.NotNull(captured.TagObjects.FirstOrDefault(pair => pair.Key == "runesvaner.cost.total").Key);
    }

    private static PriceEntry Entry(
        decimal? batchDiscount = null,
        RunesvanerModalPricing? modal = null,
        bool reasoningIncludedInOutput = true)
        => new(
            "openai",
            "gpt-5",
            2.0m,
            0.5m,
            4.0m,
            null,
            null,
            batchDiscount ?? 0m,
            reasoningIncludedInOutput,
            modal);

    private static RunesvanerUsage Usage(
        RunesvanerUsage? overrideUsage = null,
        RunesvanerModalUsage? modal = null)
        => overrideUsage ?? new RunesvanerUsage(
            1_000,
            500,
            null,
            null,
            UsageSource.Provider,
            modal ?? default);

    private static RunesvanerRequestRecord Record(RunesvanerUsage usage) => new(
        "runesvaner.request.v1",
        "modal-1",
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
        1_000,
        500,
        "Ok",
        usage,
        [],
        null,
        new CostBreakdown(
            "USD",
            2m,
            0m,
            0.002m,
            null,
            2.002m,
            CostStatus.Known,
            "v1",
            "openai/gpt-5"),
        null,
        "session-1");

    private sealed class MultimodalChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var usage = new UsageDetails
            {
                InputTokenCount = 900,
                OutputTokenCount = 200,
                AdditionalCounts = new AdditionalPropertiesDictionary<long>
                {
                    ["image_tokens"] = 640,
                    ["audio_tokens"] = 150,
                    ["audio_duration_seconds"] = 30,
                },
            };

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "a cat"))
            {
                ModelId = options?.ModelId,
                Usage = usage,
            });
        }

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
