using System.Globalization;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Runesvaner;
using Runesvaner.Exporters.OpenTelemetry;

namespace Runesvaner.UnitTests;

public sealed class OpenTelemetryExporterTests
{
    [Fact]
    public async Task Export_EmitsSpanMetricsAndTags()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        var meterName = sourceName;
        Activity? captured = null;

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity
        };
        ActivitySource.AddActivityListener(activityListener);

        var metrics = new List<(string Name, double Value)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == meterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<double>((instrument, value, _, _) => metrics.Add((instrument.Name, value)));
        meterListener.SetMeasurementEventCallback<long>((instrument, value, _, _) => metrics.Add((instrument.Name, value)));
        meterListener.Start();

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(meterName));

        var record = new RunesvanerRequestRecord(
            "runesvaner.request.v1",
            "otel-1",
            "Chat",
            "openai",
            "gpt-5",
            "gpt-5-2026",
            DateTimeOffset.UtcNow,
            1_000,
            500,
            "Ok",
            new RunesvanerUsage(10, 5, 4, null, UsageSource.Provider),
            new[]
            {
                new RunesvanerSegment(SegmentKind.Generation, 0, 1_000, false, SegmentMeasurement.Stopwatch)
            },
            new Dictionary<string, string> { ["feature"] = "test" },
            new CostBreakdown("USD", 0.001m, 0.0001m, 0.002m, 0m, 0.0031m, CostStatus.Known, "test-1"),
            new RunesvanerStreamStats(500, null, 2, 100, 120, true, 25.0, false, false, "stop"));

        exporter.Export(record);

        Assert.NotNull(captured);
        Assert.Equal("chat", captured!.GetTagItem("gen_ai.operation.name"));
        Assert.Equal("openai", captured.GetTagItem("gen_ai.provider.name"));
        Assert.Equal("gpt-5", captured.GetTagItem("gen_ai.request.model"));
        Assert.Equal(10L, captured.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(5L, captured.GetTagItem("gen_ai.usage.output_tokens"));
        // GenAI semantic-convention names, not Runesvaner's own spelling (docs/06-observability-model.md §11).
        Assert.Equal(4L, captured.GetTagItem("gen_ai.usage.cache_read.input_tokens"));
        Assert.Equal("provider", captured.GetTagItem("runesvaner.usage.source"));
        Assert.Equal(1, captured.Events.Count(activityEvent => activityEvent.Name == "segment"));

        Assert.Contains(metrics, metric =>
            metric.Name == "runesvaner.ai.request.duration" && Math.Abs(metric.Value - 0.001) < 0.000001);
        Assert.Contains(metrics, metric =>
            metric.Name == "runesvaner.ai.ttft" && Math.Abs(metric.Value - 0.0005) < 0.000001);
        Assert.Contains(metrics, metric =>
            metric.Name == "runesvaner.ai.tokens" && metric.Value == 10);
        Assert.Contains(metrics, metric =>
            metric.Name == "runesvaner.ai.cost" && Math.Abs(metric.Value - 0.0031) < 0.000001);
    }
    [Fact]
    public async Task Export_KeepsPerCallIdentifiersOffMetricLabels()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        var capturedKeys = new List<List<string>>();

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == sourceName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>(
            (Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
                capturedKeys.Add(KeysOf(tags)));
        meterListener.SetMeasurementEventCallback<double>(
            (Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
                capturedKeys.Add(KeysOf(tags)));
        meterListener.Start();

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));

        exporter.Export(Record(status: "Ok", segments: null, cached: 4));

        Assert.NotEmpty(capturedKeys);

        // docs/06-observability-model.md §9.2 prohibits request, trace, and session identifiers as metric
        // labels: each one turns a single call into a time series and exhausts a collector.
        foreach (var keys in capturedKeys)
        {
            Assert.DoesNotContain("runesvaner.request_id", keys);
            Assert.DoesNotContain("runesvaner.session_id", keys);
            Assert.DoesNotContain("runesvaner.trace_id", keys);
        }
    }

    [Fact]
    public async Task Export_RecordsCacheHitsAndNonGenerationHistograms()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        var metrics = new List<string>();

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == sourceName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<double>(
            (Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
                metrics.Add(instrument.Name));
        meterListener.SetMeasurementEventCallback<long>(
            (Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
                metrics.Add(instrument.Name));
        meterListener.Start();

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));

        exporter.Export(Record(
            status: "Ok",
            segments:
            [
                new RunesvanerSegment(SegmentKind.VectorSearch, 0, 250, false, SegmentMeasurement.Stopwatch),
                new RunesvanerSegment(SegmentKind.Tool, 250, 150, false, SegmentMeasurement.Stopwatch),
            ],
            cached: 8));

        // These are the §9 instruments that had no producer at all.
        Assert.Contains("runesvaner.ai.cache.hits", metrics);
        Assert.Contains("runesvaner.ai.vector.search.duration", metrics);
        Assert.Contains("runesvaner.ai.tool.duration", metrics);
    }

    [Fact]
    public async Task Export_MarksFailedRecordsWithErrorSemantics()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        Activity? captured = null;

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity,
        };
        ActivitySource.AddActivityListener(activityListener);

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));

        exporter.Export(Record(status: "Error", segments: null, cached: null));

        Assert.NotNull(captured);
        Assert.Equal(ActivityStatusCode.Error, captured!.Status);
        Assert.Equal("error", captured.GetTagItem("error.type"));

        // The recorded endpoint answers the convention attributes that identify which provider was slow.
        Assert.Equal("api.example.com", captured.GetTagItem("server.address"));
    }

    [Fact]
    public async Task CollectorMetrics_FollowThePipelineEvents()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        var measurements = new List<(string Name, double Value, string? Label)>();
        var monitor = new RunesvanerSelfMonitor();

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == sourceName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>(
            (Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
                measurements.Add((instrument.Name, value, TagValue(tags, "reason"))));
        meterListener.SetMeasurementEventCallback<double>(
            (Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
                measurements.Add((instrument.Name, value, TagValue(tags, "store"))));
        meterListener.Start();

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));
        using var link = exporter.ObserveCollector(monitor);

        monitor.RecordEnqueued();
        monitor.SetQueueLength(3);
        monitor.RecordDropped(RunesvanerDropReasons.QueueFull);
        monitor.RecordWritten(TimeSpan.FromMilliseconds(12), "sqlite");

        Assert.Contains(measurements, m => m.Name == "runesvaner.collector.dropped" && m.Label == "queue_full");
        Assert.Contains(
            measurements,
            m => m.Name == "runesvaner.collector.write.duration" && m.Label == "sqlite");

        // The queue length is an observable gauge, which only a metric reader collects; the OTLP export test
        // covers its value. Here the observable contract is that the observer is installed.
        Assert.NotNull(monitor.Observer);
    }

    [Fact]
    public async Task CollectorMetrics_DetachStopsTheObserver()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        var monitor = new RunesvanerSelfMonitor();

        var exporter = new RunesvanerOpenTelemetryExporter(new ActivitySource(sourceName), new Meter(sourceName));
        exporter.ObserveCollector(monitor);
        Assert.NotNull(monitor.Observer);

        await exporter.DisposeAsync();

        // A stale observer would throw inside the write path once the meter is gone.
        Assert.Null(monitor.Observer);
    }

    private static List<string> KeysOf(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var keys = new List<string>(tags.Length);

        foreach (var tag in tags)
        {
            keys.Add(tag.Key);
        }

        return keys;
    }

    private static string? TagValue(ReadOnlySpan<KeyValuePair<string, object?>> tags, string? key)
    {
        foreach (var tag in tags)
        {
            if (key is null || string.Equals(tag.Key, key, StringComparison.Ordinal))
            {
                return tag.Value?.ToString();
            }
        }

        return null;
    }

    [Fact]
    public async Task Export_LinkedRecordCarriesTheParentRequestIdTag()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        Activity? captured = null;

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity,
        };
        ActivitySource.AddActivityListener(activityListener);

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));

        exporter.Export(Record("Ok", null, null) with { ParentRequestId = "step-1" });

        Assert.NotNull(captured);

        // The link goes out as a span attribute. It is never a metric label: request identifiers are unbounded
        // (docs/06-observability-model.md §9.2).
        Assert.Equal("step-1", captured!.GetTagItem("runesvaner.parent_request_id"));

        captured = null;
        exporter.Export(Record("Ok", null, null));

        // An ordinary call has no parent, and the tag is absent rather than empty, so a backend cannot read a
        // blank string as a link to a step that does not exist.
        Assert.NotNull(captured);
        Assert.DoesNotContain(captured!.TagObjects, tag => tag.Key == "runesvaner.parent_request_id");
    }

    [Fact]
    public async Task Export_RateLimitEvidencePublishesAttributesAndFraction()
    {
        var sourceName = $"Runesvaner.Test.{Guid.NewGuid():N}";
        Activity? captured = null;
        var measurements = new List<(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity,
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == sourceName
                && instrument.Name == "runesvaner.ai.ratelimit.remaining_fraction")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, tags.ToArray())));
        meterListener.Start();

        await using var exporter = new RunesvanerOpenTelemetryExporter(
            new ActivitySource(sourceName),
            new Meter(sourceName));

        var record = Record("Ok", null, null) with
        {
            RateLimit = RunesvanerRateLimit.FromHeaders(
            [
                new("x-ratelimit-limit-requests", "500"),
                new("x-ratelimit-remaining-requests", "307"),
                new("retry-after", "3"),
            ]),
        };

        Assert.NotNull(record.RateLimit);
        exporter.Export(record);

        Assert.NotNull(captured);

        // The provider asked for three seconds, and the tier that ran down is named on the span. A dashboard
        // reads "throttled on output tokens in 40s" only if both survive the export.
        Assert.Equal(3d, Convert.ToDouble(captured!.GetTagItem("runesvaner.rate_limit.retry_after_s"), CultureInfo.InvariantCulture));
        Assert.Equal(false, captured.GetTagItem("runesvaner.rate_limit.throttled"));
        Assert.Equal("x-ratelimit-remaining-requests", captured.GetTagItem("runesvaner.rate_limit.tier"));
        Assert.Equal(307L, captured.GetTagItem("runesvaner.rate_limit.x-ratelimit-remaining-requests"));
        Assert.NotNull(captured.GetTagItem("runesvaner.rate_limit.x-ratelimit-limit-requests"));

        var point = Assert.Single(measurements);
        Assert.Equal("runesvaner.ai.ratelimit.remaining_fraction", point.Instrument);
        Assert.Equal(307d / 500d, point.Value, 6);
        Assert.DoesNotContain(point.Tags, tag => string.Equals(tag.Key, "runesvaner.rate_limit.tier", StringComparison.Ordinal));
    }

    private static RunesvanerRequestRecord Record(string status, RunesvanerSegment[]? segments, long? cached) => new(
        "runesvaner.request.v1",
        Guid.NewGuid().ToString("N"),
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        DateTimeOffset.UtcNow,
        1_000,
        500,
        status,
        new RunesvanerUsage(100, 50, cached, null, UsageSource.Provider),
        segments ?? [new RunesvanerSegment(SegmentKind.Generation, 0, 1_000, false, SegmentMeasurement.Stopwatch)],
        new Dictionary<string, string> { ["endpoint"] = "https://api.example.com/v1" },
        new CostBreakdown("USD", 0.001m, 0m, 0.002m, null, 0.003m, CostStatus.Known, "v1", "openai/gpt-5"));

}