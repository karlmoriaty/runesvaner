using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Runesvaner.Exporters.OpenTelemetry;

/// <summary>Exports Runesvaner records as OpenTelemetry spans and metrics.</summary>
public sealed class RunesvanerOpenTelemetryExporter : IAsyncDisposable
{
    /// <summary>The ActivitySource and Meter name used by the exporter.</summary>
    public const string SourceName = "Runesvaner.AI";

    /// <summary>Request duration boundaries from docs/06-observability-model.md §9.1, in seconds.</summary>
    internal static readonly double[] RequestDurationBuckets =
        [0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];

    /// <summary>TTFT boundaries from docs/06-observability-model.md §9.1, in seconds.</summary>
    internal static readonly double[] TtftBuckets =
        [0.01, 0.025, 0.05, 0.1, 0.2, 0.4, 0.8, 1.6, 3.2, 6.4, 12.8];

    private const string TracesPath = "/v1/traces";
    private const string MetricsPath = "/v1/metrics";

    private readonly TracerProvider? _tracerProvider;
    private readonly MeterProvider? _meterProvider;
    private readonly ActivitySource _activitySource;
    private readonly Meter _meter;
    private readonly Histogram<double> _requestDuration;
    private readonly Histogram<double> _ttft;
    private readonly Counter<long> _tokens;
    private readonly Counter<double> _cost;
    private readonly Counter<long> _requests;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _cacheHits;
    private readonly Histogram<double> _vectorDuration;
    private readonly Histogram<double> _toolDuration;
    private readonly Histogram<double> _remainingFraction;

    // Created when a collector monitor is attached, so an unwired pipeline publishes nothing.
    private Counter<long>? _collectorDropped;
    private Histogram<double>? _collectorWriteDuration;
    private ObservableGauge<long>? _collectorQueueLength;
    private volatile CollectorLink? _collectorLink;

    /// <summary>Creates an exporter over custom ActivitySource and Meter instances.</summary>
    public RunesvanerOpenTelemetryExporter(ActivitySource? activitySource = null, Meter? meter = null)
    {
        _activitySource = activitySource ?? new ActivitySource(SourceName);
        _meter = meter ?? new Meter(SourceName);
        _requestDuration = _meter.CreateHistogram<double>("runesvaner.ai.request.duration", "s");
        _ttft = _meter.CreateHistogram<double>("runesvaner.ai.ttft", "s");
        _tokens = _meter.CreateCounter<long>("runesvaner.ai.tokens", "{token}");
        _cost = _meter.CreateCounter<double>("runesvaner.ai.cost", "{usd}");
        _requests = _meter.CreateCounter<long>("runesvaner.ai.requests", "{request}");
        _retries = _meter.CreateCounter<long>("runesvaner.ai.retries", "{retry}");

        // Instrument set from docs/06-observability-model.md §9. Cache hits count records that read a
        // prompt cache; the two histograms cover the segments that are not a provider text generation.
        _cacheHits = _meter.CreateCounter<long>("runesvaner.ai.cache.hits", "{hit}");
        _vectorDuration = _meter.CreateHistogram<double>("runesvaner.ai.vector.search.duration", "s");
        _toolDuration = _meter.CreateHistogram<double>("runesvaner.ai.tool.duration", "s");

        // How much of the allowance was left when the call was made. A fraction rather than the raw remaining
        // count, because "307" means nothing without the tier it was measured against, and tiers differ by
        // model, plan and window.
        _remainingFraction = _meter.CreateHistogram<double>(
            "runesvaner.ai.ratelimit.remaining_fraction",
            "{fraction}",
            "Remaining allowance divided by the limit the same response reported, for one tier.");

        // Collector self-observation is created on demand in ObserveCollector: an always-on gauge would
        // publish a queue length of zero for a pipeline nobody wired up, which reads as "healthy" to an
        // operator watching for lost records. A Meter permits creating instruments after construction.
    }

    /// <summary>
    /// Publishes the counters of a <see cref="RunesvanerSelfMonitor"/> as collector metrics. The observer is
    /// installed on the monitor and removed with the returned disposable, so a disposed exporter stops
    /// reporting.
    /// </summary>
    /// <param name="monitor">Counters maintained by the recorder and background writer.</param>
    /// <returns>A disposable that detaches the observer.</returns>
    public IDisposable ObserveCollector(RunesvanerSelfMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);

        _collectorDropped ??= _meter.CreateCounter<long>("runesvaner.collector.dropped", "{event}");
        _collectorWriteDuration ??= _meter.CreateHistogram<double>(
            "runesvaner.collector.write.duration",
            "s");
        _collectorQueueLength ??= _meter.CreateObservableGauge(
            "runesvaner.collector.queue.length",
            ReadQueueLength,
            "{item}");

        var link = new CollectorLink(this, monitor);
        _collectorLink = link;
        monitor.Observer = link;
        return link;
    }

    private long ReadQueueLength() => _collectorLink?.Monitor.Snapshot().QueueLength ?? 0;

    private RunesvanerOpenTelemetryExporter(
        TracerProvider tracerProvider,
        MeterProvider meterProvider)
        : this()
    {
        _tracerProvider = tracerProvider;
        _meterProvider = meterProvider;
    }

    /// <summary>Creates an OTLP exporter with the supplied endpoint and protocol.</summary>
    public static RunesvanerOpenTelemetryExporter Create(
        Action<RunesvanerOpenTelemetryOptions>? configure = null)
    {
        var options = new RunesvanerOpenTelemetryOptions();
        configure?.Invoke(options);

        var resource = ResourceBuilder.CreateDefault().AddService(options.ServiceName);

        var tracesEndpoint = ResolveEndpoint(options.Endpoint, TracesPath, options.Protocol);
        var metricsEndpoint = ResolveEndpoint(options.Endpoint, MetricsPath, options.Protocol);

        var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resource)
            .AddSource(SourceName)
            .AddOtlpExporter(otlp =>
            {
                otlp.Endpoint = tracesEndpoint;
                otlp.Protocol = options.Protocol;
            })
            .Build()
            ?? throw new InvalidOperationException("Failed to create the OpenTelemetry TracerProvider.");

        var meterProvider = Sdk.CreateMeterProviderBuilder()
            .SetResourceBuilder(resource)
            .AddMeter(SourceName)
            // The documented histogram boundaries (docs/06-observability-model.md §9.1). Without them the
            // collector picks its own buckets, so a dashboard built against the documented boundaries and a
            // run through this exporter would not agree. Exemplars are deliberately not configured: this SDK
            // version exposes no exemplar filter, and metrics are recorded inside the activity scope so a
            // collector that supports exemplars still sees a parent to tie them to.
            .AddView("runesvaner.ai.request.duration", new ExplicitBucketHistogramConfiguration
            {
                Boundaries = RequestDurationBuckets,
            })
            .AddView("runesvaner.ai.ttft", new ExplicitBucketHistogramConfiguration
            {
                Boundaries = TtftBuckets,
            })
            .AddOtlpExporter(otlp =>
            {
                otlp.Endpoint = metricsEndpoint;
                otlp.Protocol = options.Protocol;
            })
            .Build()
            ?? throw new InvalidOperationException("Failed to create the OpenTelemetry MeterProvider.");

        var exporter = new RunesvanerOpenTelemetryExporter(tracerProvider, meterProvider);

        if (options.Collector is { } monitor)
        {
            exporter.ObserveCollector(monitor);
        }

        return exporter;
    }

    /// <summary>
    /// Points one configured endpoint at each signal's OTLP path. The OTLP exporter uses the
    /// configured path verbatim, so handing a full <c>/v1/traces</c> URL to the metric exporter
    /// would post metric payloads to the trace path.
    /// </summary>
    private static Uri ResolveEndpoint(Uri endpoint, string signalPath, OtlpExportProtocol protocol)
    {
        if (protocol != OtlpExportProtocol.HttpProtobuf)
        {
            // gRPC addresses the collector service method itself; a path would break the call.
            return endpoint;
        }

        var path = endpoint.AbsolutePath;

        if (path.Length <= 1)
        {
            return WithPath(endpoint, signalPath);
        }

        foreach (var known in new[] { TracesPath, MetricsPath })
        {
            if (path.EndsWith(known, StringComparison.OrdinalIgnoreCase))
            {
                return WithPath(endpoint, path[..^known.Length].TrimEnd('/') + signalPath);
            }
        }

        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return WithPath(endpoint, path[..^3].TrimEnd('/') + signalPath);
        }

        // Any other path is an explicit gateway rewrite; keep it for both signals.
        return endpoint;
    }

    private static Uri WithPath(Uri endpoint, string path)
        => new UriBuilder(endpoint) { Path = path }.Uri;

    /// <summary>Emits spans, segments, metrics, and usage for one record.</summary>
    public void Export(RunesvanerRequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        // Metrics are recorded inside the activity scope so an exemplar-enabled histogram can attach the
        // span context, which is what lets a latency spike be clicked through to the request that caused it.
        using (var activity = _activitySource.StartActivity(record.Operation, ActivityKind.Client))
        {
            if (activity is not null)
            {
                activity.SetStartTime(record.StartedAtUtc.UtcDateTime);
                activity.SetEndTime(record.StartedAtUtc.UtcDateTime.AddTicks(record.DurationUs * 10));

                foreach (var tag in SpanTags(record))
                {
                    activity.SetTag(tag.Key, tag.Value);
                }

                foreach (var segment in record.Segments)
                {
                    var segmentTags = new ActivityTagsCollection
                    {
                        { "runesvaner.segment.kind", segment.Kind.ToString().ToLowerInvariant() },
                        { "runesvaner.segment.start_offset_us", segment.StartOffsetUs },
                        { "runesvaner.segment.duration_us", segment.DurationUs },
                        { "runesvaner.segment.estimated", segment.Estimated },
                        { "runesvaner.segment.measurement", segment.Measurement.ToString().ToLowerInvariant() },
                        { "runesvaner.segment.lane", segment.Lane }
                    };

                    activity.AddEvent(new ActivityEvent(
                        "segment",
                        record.StartedAtUtc.AddTicks(segment.StartOffsetUs * 10),
                        segmentTags));
                }

                if (!string.Equals(record.Status, "Ok", StringComparison.OrdinalIgnoreCase))
                {
                    // Without a status the span looks healthy in every tracing UI while the record says the
                    // call failed, which is precisely the correlation the exporter exists to provide.
                    activity.SetStatus(ActivityStatusCode.Error, record.Status.ToLowerInvariant());
                }

                activity.Stop();
            }

            ExportMetrics(record);
        }
    }

    private void ExportMetrics(RunesvanerRequestRecord record)
    {
        var tags = MetricTags(record);
        _requests.Add(1, tags);
        _requestDuration.Record(record.DurationUs / 1_000_000.0, tags);

        if (record.Attempt > 1)
        {
            _retries.Add(record.Attempt - 1, RetryTags(record));
        }

        if (record.TtftUs is { } ttftUs)
        {
            _ttft.Record(ttftUs / 1_000_000.0, tags);
        }

        if (record.RateLimit is { } quota
            && quota.TryRemainingFraction(out var remaining, out _)
            && remaining is { } fraction)
        {
            // Only the ratio is published as a metric; the tier name, the individual counters and the requested
            // backoff stay on the span, because a label per provider tier would be a new time series every time
            // a provider adds one (docs/06-observability-model.md §9.2).
            _remainingFraction.Record(fraction, tags);
        }

        if (record.Usage is { } usage)
        {
            AddTokens(usage.InputTokens, "input", record);
            AddTokens(usage.OutputTokens, "output", record);
            AddTokens(usage.CachedInputTokens, "cached", record);
            AddTokens(usage.ReasoningTokens, "reasoning", record);
            AddTokens(usage.Modal.ImageTokens, "image", record);
            AddTokens(usage.Modal.AudioTokens, "audio", record);

            if (usage.CachedInputTokens > 0)
            {
                // A cache hit is a record that read from the prompt cache; counting records rather than
                // tokens keeps the rate comparable with runesvaner.ai.requests.
                _cacheHits.Add(1, tags);
            }
        }

        // Segment-derived instruments: these are the two measured spans that are not a text generation.
        foreach (var segment in record.Segments)
        {
            switch (segment.Kind)
            {
                case SegmentKind.VectorSearch:
                    _vectorDuration.Record(segment.DurationUs / 1_000_000.0, tags);
                    break;
                case SegmentKind.Tool:
                    _toolDuration.Record(segment.DurationUs / 1_000_000.0, tags);
                    break;
            }
        }

        if (record.Cost is { Status: CostStatus.Known, Total: { } total } cost)
        {
            var costTags = tags;
            costTags.Add("runesvaner.cost.currency", cost.Currency);
            _cost.Add((double)total, costTags);
        }
    }

    /// <summary>Flushes and disposes the tracer and meter providers.</summary>
    public ValueTask DisposeAsync()
    {
        // Detach first: an observer pointing at a disposed meter would throw inside the write path.
        _collectorLink?.Dispose();
        _tracerProvider?.Dispose();
        _meterProvider?.Dispose();
        _activitySource.Dispose();
        _meter.Dispose();
        return ValueTask.CompletedTask;
    }

    private void AddTokens(long? value, string type, RunesvanerRequestRecord record)
    {
        if (value is null)
        {
            return;
        }

        var tags = MetricTags(record);
        tags.Add("gen_ai.token.type", type);
        _tokens.Add(value.Value, tags);
    }

    private static TagList RetryTags(RunesvanerRequestRecord record)
    {
        var tags = new TagList();
        tags = AddIfPresent(tags, "gen_ai.provider.name", record.Provider);
        tags = AddIfPresent(tags, "gen_ai.request.model", record.RequestModel);
        tags = AddIfPresent(
            tags,
            "error.type",
            record.Tags is { } recordTags && recordTags.TryGetValue("http.retriedStatus", out var status)
                ? status
                : record.Status);
        return tags;
    }

    /// <summary>
    /// Low-cardinality metric labels. docs/06-observability-model.md §9.2 prohibits request, trace, and
    /// session identifiers as metric labels: the exporter used to put <c>runesvaner.request_id</c> on every
    /// metric, which turns a per-call identifier into a time-series and exhausts a collector's memory.
    /// Identifiers stay on the span, where they belong.
    /// </summary>
    private static TagList MetricTags(RunesvanerRequestRecord record)
    {
        var tags = new TagList
        {
            { "gen_ai.operation.name", record.Operation.ToLowerInvariant() },
            { "runesvaner.status", record.Status.ToLowerInvariant() },
        };

        tags = AddIfPresent(tags, "gen_ai.provider.name", record.Provider);
        tags = AddIfPresent(tags, "gen_ai.request.model", record.RequestModel ?? record.ResponseModel);
        return tags;
    }

    private static TagList SpanTags(RunesvanerRequestRecord record)
    {
        var tags = new TagList
        {
            { "gen_ai.operation.name", record.Operation.ToLowerInvariant() },
            { "runesvaner.request_id", record.RequestId },
            { "runesvaner.status", record.Status },
            { "runesvaner.attempt", Math.Max(1, record.Attempt) },
            { "runesvaner.duration_us", record.DurationUs }
        };

        // The agent-tree link is a span attribute, never a metric label: request identifiers are unbounded
        // (docs/06-observability-model.md §9.2).
        tags = AddIfPresent(tags, "runesvaner.parent_request_id", record.ParentRequestId);

        if (record.RateLimit is { } evidence)
        {
            tags.Add("runesvaner.rate_limit.throttled", evidence.Throttled);

            if (evidence.RetryAfter is { } wait)
            {
                tags.Add("runesvaner.rate_limit.retry_after_s", Math.Round(wait.TotalSeconds, 3));
            }

            if (evidence.TryRemainingFraction(out var left, out var tier) && left is { } ratio)
            {
                tags.Add("runesvaner.rate_limit.remaining_fraction", Math.Round(ratio, 6));
                tags.Add("runesvaner.rate_limit.tier", tier);
            }

            // Per-field attributes rather than one folded summary: which tier the provider reported is the
            // difference between "throttled" and "throttled on output tokens", and a name is not a label.
            foreach (var field in evidence.Fields)
            {
                object? value = field.Numeric is { } numeric
                    ? numeric
                    : field.Duration is { } interval
                        ? Math.Round(interval.TotalSeconds, 3)
                        : field.Text;

                if (value is not null)
                {
                    tags.Add($"runesvaner.rate_limit.{field.Name}", value);
                }
            }
        }
        tags = AddIfPresent(tags, "gen_ai.provider.name", record.Provider);
        tags = AddIfPresent(tags, "gen_ai.request.model", record.RequestModel);
        tags = AddIfPresent(tags, "gen_ai.response.model", record.ResponseModel);

        if (record.TtftUs is { } ttftUs)
        {
            tags.Add("runesvaner.ttft_us", ttftUs);
        }

        if (record.Usage is { } usage)
        {
            if (usage.InputTokens is { } inputTokens)
            {
                tags.Add("gen_ai.usage.input_tokens", inputTokens);
            }

            if (usage.OutputTokens is { } outputTokens)
            {
                tags.Add("gen_ai.usage.output_tokens", outputTokens);
            }

            if (usage.CachedInputTokens is { } cachedInputTokens)
            {
                tags.Add("gen_ai.usage.cache_read.input_tokens", cachedInputTokens);
            }

            if (usage.ReasoningTokens is { } reasoningTokens)
            {
                tags.Add("gen_ai.usage.reasoning.output_tokens", reasoningTokens);
            }

            if (usage.Modal is { } modal)
            {
                // The unit travels with the quantity: a bare number cannot be audited against a bill that
                // charges per image, per second, and per token for different models.
                if (modal.ImageTokens is { } imageTokens)
                {
                    tags.Add("runesvaner.usage.image_tokens", imageTokens);
                }

                if (modal.ImageCount is { } imageCount)
                {
                    tags.Add("runesvaner.usage.image_count", imageCount);
                }

                if (modal.ImageTokens is not null || modal.ImageCount is not null)
                {
                    tags.Add("runesvaner.usage.image_unit", modal.ImageUnit.ToString().ToLowerInvariant());
                }

                if (modal.AudioTokens is { } audioTokens)
                {
                    tags.Add("runesvaner.usage.audio_tokens", audioTokens);
                }

                if (modal.AudioSeconds is { } audioSeconds)
                {
                    tags.Add("runesvaner.usage.audio_seconds", audioSeconds);
                }

                if (modal.AudioTokens is not null || modal.AudioSeconds is not null)
                {
                    tags.Add("runesvaner.usage.audio_unit", modal.AudioUnit.ToString().ToLowerInvariant());
                }

                if (modal.Characters is { } characters)
                {
                    tags.Add("runesvaner.usage.characters", characters);
                }
            }

            tags.Add("runesvaner.usage.source", usage.Source.ToString().ToLowerInvariant());
        }

        if (!string.Equals(record.Status, "Ok", StringComparison.OrdinalIgnoreCase))
        {
            // The GenAI conventions put a low-cardinality error class on the span; the retried HTTP status is
            // a better classification than the generic request status when the transport recorded one.
            tags = AddIfPresent(
                tags,
                "error.type",
                record.Tags is { } statusTags && statusTags.TryGetValue("http.retriedStatus", out var retried)
                    ? retried
                    : record.Status.ToLowerInvariant());
        }

        // server.address and server.port are convention attributes the recorded endpoint can answer, and
        // they are what makes a slow provider identifiable in a tracing UI.
        if (record.Tags is { } endpointTags && endpointTags.TryGetValue("endpoint", out var endpoint)
            && Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed)
            && !string.IsNullOrEmpty(parsed!.Host))
        {
            tags.Add("server.address", parsed.Host);

            var port = parsed.IsDefaultPort ? null : parsed.Port.ToString(CultureInfo.InvariantCulture);
            tags = AddIfPresent(tags, "server.port", port);
        }

        if (record.PossibleDuplicateBilling)
        {
            // A retry of an attempt whose billing cannot be established: docs/06-observability-model.md §7.3
            // reports that as an unknown billing status rather than a silent extra charge.
            tags = AddIfPresent(tags, "billing.status", "unknown");
        }

        if (record.Cost is { } cost)
        {
            tags.Add("runesvaner.cost.status", cost.Status.ToString().ToLowerInvariant());
            tags.Add("runesvaner.cost.currency", cost.Currency);
            tags.Add("runesvaner.price_table.version", cost.PriceTableVersion);

            if (cost.Total is { } total)
            {
                tags.Add("runesvaner.cost.total", (double)total);
            }

            if (cost.Modal is { } modalCost)
            {
                if (modalCost.Image is { } image)
                {
                    tags.Add("runesvaner.cost.image", (double)image);
                }

                if (modalCost.Audio is { } audio)
                {
                    tags.Add("runesvaner.cost.audio", (double)audio);
                }

                if (modalCost.Characters is { } characters)
                {
                    tags.Add("runesvaner.cost.characters", (double)characters);
                }
            }
        }

        if (record.Stream is { } stream)
        {
            tags.Add("runesvaner.stream.chunk_count", stream.ChunkCount);
            tags.Add("runesvaner.stream.itl_estimated", stream.ItlEstimated);
            tags.Add("runesvaner.stream.cancelled", stream.Cancelled);
            tags.Add("runesvaner.stream.interrupted", stream.Interrupted);

            if (stream.ItlP95Us is { } itlP95Us)
            {
                tags.Add("runesvaner.stream.itl_p95_us", itlP95Us);
            }

            if (stream.TokensPerSecond is { } tokensPerSecond)
            {
                tags.Add("runesvaner.stream.tokens_per_second", tokensPerSecond);
            }

            if (stream.FinishReason is { Length: > 0 } finishReason)
            {
                // docs/06 §11 maps the finish reason onto the plural array attribute of the GenAI
                // conventions, not a single string.
                tags.Add("gen_ai.response.finish_reasons", new[] { finishReason });
            }
        }

        if (record.Tags is { } customTags)
        {
            foreach (var tag in customTags)
            {
                tags.Add($"runesvaner.tag.{tag.Key}", tag.Value);
            }
        }

        return tags;
    }

    /// <summary>
    /// Bridges collector events to instruments. Installed as the monitor's observer and detached on dispose,
    /// so a stopped exporter cannot keep publishing into a released meter.
    /// </summary>
    private sealed class CollectorLink(RunesvanerOpenTelemetryExporter exporter, RunesvanerSelfMonitor monitor)
        : IRunesvanerCollectorObserver, IDisposable
    {
        /// <summary>Gets the monitored counters this link reads the queue length from.</summary>
        public RunesvanerSelfMonitor Monitor { get; } = monitor;

        public void OnDropped(string reason)
        {
            exporter._collectorDropped?.Add(1, new TagList { { "reason", reason } });
        }

        public void OnWriteCompleted(TimeSpan elapsed, string store)
        {
            exporter._collectorWriteDuration?.Record(
                elapsed.TotalSeconds,
                new TagList { { "store", store } });
        }

        public void Dispose()
        {
            // Only clear the hook if nobody replaced it in the meantime.
            if (Monitor.Observer == this)
            {
                Monitor.Observer = null;
            }

            if (exporter._collectorLink == this)
            {
                exporter._collectorLink = null;
            }
        }
    }

    private static TagList AddIfPresent(TagList tags, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            tags.Add(key, value);
        }

        return tags;
    }
}