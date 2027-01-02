using System.Text.Json.Serialization;

namespace Runesvaner;

/// <summary>Persisted record for one logical AI request.</summary>
public sealed record RunesvanerRequestRecord(
    string Schema,
    string RequestId,
    string Operation,
    string? Provider,
    string? RequestModel,
    string? ResponseModel,
    DateTimeOffset StartedAtUtc,
    long DurationUs,
    long? TtftUs,
    string Status,
    RunesvanerUsage? Usage,
    RunesvanerSegment[] Segments,
    Dictionary<string, string>? Tags,
    CostBreakdown? Cost = null,
    RunesvanerStreamStats? Stream = null,
    string? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunesvanerContentCapture? Content = null,
    int Attempt = 1,
    bool PossibleDuplicateBilling = false,
    double SamplingWeight = 1,
    string? Application = null,
    string? Environment = null,
    string? TenantHash = null,
    string? UserHash = null,
    RunesvanerTraceContext Trace = default,
    string? ParentRequestId = null,
    RunesvanerRateLimit? RateLimit = null);

/// <summary>
/// W3C trace correlation for one request, so a captured call can be joined with the spans of the service and
/// the agent steps around it (docs/05-technical-design.md §9.2 lists trace_id on the requests row).
/// Values are lowercase hex as produced by <c>System.Diagnostics</c>; an all-zero identifier is stored as null,
/// because that is what an absent <see cref="System.Diagnostics.Activity"/> reports.
/// </summary>
/// <param name="TraceId">32 hex digit trace identifier.</param>
/// <param name="SpanId">16 hex digit identifier of the span the request ran under.</param>
/// <param name="ParentId">16 hex digit identifier of the span that started the trace, when it differs.</param>
public readonly record struct RunesvanerTraceContext(
    string? TraceId = null,
    string? SpanId = null,
    string? ParentId = null);

/// <summary>Source-generated JSON context for request records and cost breakdowns.</summary>
[JsonSourceGenerationOptions(WriteIndented = false, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RunesvanerRequestRecord))]
[JsonSerializable(typeof(RunesvanerRequestRecord[]))]
[JsonSerializable(typeof(CostBreakdown))]
[JsonSerializable(typeof(RunesvanerStreamStats))]
[JsonSerializable(typeof(RunesvanerModalUsage))]
[JsonSerializable(typeof(RunesvanerModalCost))]
public partial class RunesvanerJsonContext : JsonSerializerContext
{
}