using OpenTelemetry.Exporter;

namespace Runesvaner.Exporters.OpenTelemetry;

/// <summary>OTLP exporter configuration.</summary>
public sealed class RunesvanerOpenTelemetryOptions
{
    /// <summary>Gets or sets the OTLP endpoint.</summary>
    public Uri Endpoint { get; set; } = new("http://localhost:4317");

    /// <summary>Gets or sets the OTLP protocol.</summary>
    public OtlpExportProtocol Protocol { get; set; } = OtlpExportProtocol.Grpc;

    /// <summary>Gets or sets the OpenTelemetry resource service name.</summary>
    public string ServiceName { get; set; } = "runesvaner";

    /// <summary>
    /// Gets or sets the pipeline counters to publish as collector metrics. Setting this emits
    /// <c>runesvaner.collector.queue.length</c>, <c>runesvaner.collector.dropped</c>, and
    /// <c>runesvaner.collector.write.duration</c>, which is how an operator learns the collector is losing
    /// records; leave null to export request telemetry only. Counters are cumulative from the moment of
    /// attachment, so wire this before the pipeline starts recording.
    /// </summary>
    public RunesvanerSelfMonitor? Collector { get; set; }
}