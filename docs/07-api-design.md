# Public API Design

| Field | Value |
| --- | --- |
| Document status | Draft / API not frozen |
| Version | 0.1 |
| Date | 2026-11-25 |
| Audience | Engineering, early contributors |
| Related documents | `05-technical-design.md`, `06-observability-model.md` |

---

## 1. Design principles

1. **Minimal surface**: the public API exposes only what users need to compose; internal types stay `internal`.
2. **Composable**: middleware, storage, export, and price tables are all replaceable.
3. **AOT-safe**: the public API does not require reflection; no `Type` parameters for dynamic registration.
4. **Failure isolation**: collection APIs do not throw; configuration errors fail fast at startup.
5. **Version stability**: `Runesvaner.Abstractions` is the most stable; experimental APIs are marked `[Experimental]`.
6. **No dependency on a specific AI SDK**: the core does not reference MEAI; MEAI integration lives in a separate package.

---

## 2. Namespaces

| Namespace | Contents |
| --- | --- |
| `Runesvaner` | Core entry points, options, scopes |
| `Runesvaner.Abstractions` | Public models, enums, interfaces |
| `Runesvaner.AI` | AI-specific models (Usage, Cost, Stream) |
| `Runesvaner.Storage` | Storage interfaces and implementations |
| `Runesvaner.Exporters` | Export interfaces |
| `Runesvaner.MicrosoftExtensionsAI` | MEAI extension methods |
| `Runesvaner.SemanticKernel` | SK extension methods (M3) |

---

## 3. Core entry points

### 3.1 DI extensions

    namespace Runesvaner;

    public static class RunesvanerServiceCollectionExtensions
    {
        public static IServiceCollection AddRunesvaner(
            this IServiceCollection services,
            Action<RunesvanerOptions>? configure = null);

        public static IServiceCollection AddRunesvaner(
            this IServiceCollection services,
            IConfiguration configuration,
            Action<RunesvanerOptions>? configure = null);
    }

Behavior:

- Registers `IRunesvanerRecorder` (singleton).
- Registers `IRunesvanerStore` (default SQLite).
- Registers `IPriceTableProvider` (built-in default + user override).
- Registers `IRunesvanerClock` (default system clock).
- Registers `RunesvanerOptions` (`IOptions`).
- Does not scan assemblies; all registrations are explicit.

### 3.2 Options

    namespace Runesvaner;

    public sealed class RunesvanerOptions
    {
        public StorageOptions Storage { get; } = new();
        public SamplingOptions Sampling { get; } = new();
        public ContentCaptureOptions Content { get; } = new();
        public PricingOptions Pricing { get; } = new();
        public BudgetOptions Budgets { get; } = new();
        public ExportOptions Export { get; } = new();
        public PrivacyOptions Privacy { get; } = new();
        public string ApplicationName { get; set; } = "";
        public string Environment { get; set; } = "";
    }

    public sealed class RunesvanerHeaderPolicy
    {
        public static RunesvanerHeaderPolicy None { get; }
        public bool IsEmpty { get; }
        public int MaxValues { get; }
        public int MaxValueLength { get; }
        public string? TagName(RunesvanerHeaderDirection direction, string name);
        public string? Value(string? value);
        public IReadOnlyList<string> FindForbidden();
    }

    public enum RunesvanerHeaderDirection { Request, Response }

    // Default is Sqlite in libraries/apps; overridden to Jsonl when the CLI is published with Native AOT.
    // The CLI can explicitly select `--storage sqlite`; falls back on failure.
    public sealed class StorageOptions
    {
        public StorageMode Mode { get; set; } = StorageMode.Sqlite;
        public string Path { get; set; } = ".runesvaner";
        public long MaxFileBytes { get; set; } = 64 * 1024 * 1024;
        public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
        public long MaxTotalBytes { get; set; } = 1024L * 1024 * 1024;
    }

    public sealed class SamplingOptions
    {
        public double HeadProbability { get; set; } = 1.0;
        public bool TailSamplingEnabled { get; set; } = false;
        public TimeSpan SlowThreshold { get; set; } = TimeSpan.FromSeconds(5);
        public decimal? CostThreshold { get; set; }
    }

    public sealed class ContentCaptureOptions
    {
        public ContentCapture Capture { get; set; } = ContentCapture.None;
        public int MaxContentBytes { get; set; } = 64 * 1024;
        public TimeSpan FullCaptureRetention { get; set; } = TimeSpan.FromDays(7);
    }

    public sealed class PricingOptions
    {
        public PricingMode Mode { get; set; } = PricingMode.BuiltInWithUserOverride;
        public string? UserPriceTablePath { get; set; }
        public string Currency { get; set; } = "USD";
        public bool AllowRemoteUpdate { get; set; } = false;
    }

    public sealed class BudgetOptions
    {
        public bool Enabled { get; set; }
        public decimal? PerRequestUsd { get; set; }
        public decimal? PerTenantDailyUsd { get; set; }
        public decimal? PerFeatureDailyUsd { get; set; }
    }

    public sealed class ExportOptions
    {
        public bool EnableOtlp { get; set; }
        public string? OtlpEndpoint { get; set; }
        public string? OtlpHeaders { get; set; }
        public bool RedactBeforeExport { get; set; } = true;
    }

    public sealed class PrivacyOptions
    {
        public bool HashUserIds { get; set; } = true;
        public bool HashTenantIds { get; set; } = true;
        public string[] RedactedHeaders { get; set; } =
        [
            "Authorization",
            "api-key",
            "x-api-key",
            "cookie",
            "set-cookie"
        ];
    }

### 3.2.1 Header collection (implemented)

The sketch above groups options into nested objects; the shipped `RunesvanerOptions` keeps them flat. Header
collection is the newest of them:

```csharp
public IReadOnlyList<string> CollectRequestHeaders { get; set; }   // empty: nothing captured
public IReadOnlyList<string> CollectResponseHeaders { get; set; }  // empty: nothing captured
public int MaxCapturedHeaders { get; set; }                        // default 32
public int MaxHeaderValueLength { get; set; }                       // default 512
public RunesvanerHeaderPolicy BuildHeaderPolicy();
```

Pass the built policy to the transport:

```csharp
using var client = new HttpClient(new RunesvanerHttpHandler(
    RunesvanerHttpHandler.CreateSocketsHandler(),
    options.BuildHeaderPolicy()));
```

`RunesvanerHeaderPolicy` is the single place that decides whether a header may be stored, under which tag name, and
in what form: allowlist membership (case-insensitive), a token-grammar check on the name, the absolute denylist from
`RunesvanerRedaction`, value scrubbing through the configured `IRunesvanerContentRedactor`, the length bound, and the
refusal of control characters. `FindForbidden()` exists so `AddRunesvaner` can fail at startup rather than collect
nothing; `TagName` re-applies the same gates, so a hand-built policy cannot bypass the denylist either.

Stored tags are `header.request.<name>` and `header.response.<name>`, lowercased - direction is part of the name
because a single namespace lets one side silently overwrite the other.

### 3.3 Enums

    public enum StorageMode { Jsonl, Sqlite, Memory }

    public enum ContentCapture { None, MetadataOnly, Full }

    public enum PricingMode { BuiltInOnly, BuiltInWithUserOverride, UserOnly }

    public enum CostStatus { Known, Partial, Unknown }

    public enum BillingStatus { Billed, NotBilled, Unknown }

    public enum RunesvanerOperation
    {
        Chat,
        Rag,
        Embeddings,
        Tool,
        VectorSearch,
        Rerank,
        Agent,          // one step of an agent loop, recorded through StartOperation
        Unknown
    }

    public enum SegmentKind
    {
        Queue,
        Auth,
        Connect,
        Tls,
        Upload,
        ProviderQueue,
        Ttft,
        Generation,
        Embedding,
        Tool,
        VectorSearch,
        Serialize,
        RetryWait,
        CacheLookup,
        Unaccounted,
        Overlap,
        Rerank          // a timed rerank stage, mirrored onto an agent step (§5)
    }

---

## 4. Scopes and tags

### 4.1 Static entry points

    namespace Runesvaner;

    public static class Runesvaner
    {
        public static IRunesvanerScope BeginScope(RunesvanerTags tags);
        public static RunesvanerTags Current { get; }
    }

    public readonly struct RunesvanerTags
    {
        public string? Feature { get; init; }
        public string? Tenant { get; init; }
        public string? User { get; init; }
        public string? PromptVersion { get; init; }
        public string? Deployment { get; init; }
        public IReadOnlyDictionary<string, string>? Extra { get; init; }
    }

    public interface IRunesvanerScope : IDisposable
    {
        void SetTag(string key, string value);
    }

Semantics:

- `BeginScope` uses `AsyncLocal` and supports asynchronous flows.
- Nested scopes merge tags; the inner scope takes precedence.
- `Tenant`/`User` are hashed before storage by default (depending on `PrivacyOptions`).
- The static API is for convenience only; tests or multi-tenant scenarios can inject `IRunesvanerScopeFactory`.

### 4.2 Scope factory

    public interface IRunesvanerScopeFactory
    {
        IRunesvanerScope BeginScope(RunesvanerTags tags);
    }

---

## 5. Recorder

    namespace Runesvaner.Abstractions;

    public interface IRunesvanerRecorder
    {
        bool IsEnabled { get; }

        IRunesvanerRequest StartRequest(RunesvanerRequestInfo info);

        void RecordSegment(string requestId, RunesvanerSegment segment);

        void RecordUsage(string requestId, RunesvanerUsage usage);

        void RecordCost(string requestId, RunesvanerCost cost);

        void RecordError(string requestId, RunesvanerError error);

        void CompleteRequest(string requestId, RunesvanerRequestResult result);

        IRunesvanerOperationTrace? StartOperation(RunesvanerRequestInfo info);
    }

    public interface IRunesvanerOperationTrace : IDisposable
    {
        string RequestId { get; }
        IRunesvanerRequest StartChild(RunesvanerRequestInfo info);
        IDisposable StartTool(string toolName);
    }

    public interface IRunesvanerRequest : IDisposable
    {
        string RequestId { get; }
        void RecordSegment(RunesvanerSegment segment);
        void RecordUsage(RunesvanerUsage usage);
        void Complete(RunesvanerRequestResult result);
    }

Design intent:

- `IRunesvanerRecorder` is a low-level API for custom instrumentation.
- `StartOperation` is for one step of an agent loop: unlike an inline scope, its children stay separate records
  linked by `ParentRequestId`, and their measured durations are mirrored onto the step as segments. It returns
  null when the step was not recorded (sampling or a disabled pipeline), so callers fall back to `StartRequest`
  instead of writing children that point at a missing parent.
- `StartTool` exists because tool execution happens between model calls, where no decorator can see it; the
  handle records the measured duration when disposed, on the success path and the throwing one.
- Normal users only need `UseRunesvaner()` and `BeginScope()`.
- All methods guarantee not to throw; failures are counted via self-monitoring.

### 5.1 Public models

    public readonly record struct RunesvanerRequestInfo(
        RunesvanerOperation Operation,
        string? Provider,
        string? RequestModel,
        string? Endpoint,
        IReadOnlyDictionary<string, string>? Tags = null,
        string? ParentRequestId = null);   // set by an operation trace, or inherited from the ambient scope

    public readonly record struct RunesvanerSegment(
        SegmentKind Kind,
        long StartOffsetUs,
        long DurationUs,
        bool Estimated,
        SegmentMeasurement Measurement,
        int Lane = 0);

    public readonly record struct RunesvanerUsage(
        long? InputTokens,
        long? OutputTokens,
        long? CachedInputTokens,
        long? ReasoningTokens,
        UsageSource Source);

    public readonly record struct RunesvanerCost(
        string Currency,
        decimal? Input,
        decimal? CachedInput,
        decimal? Output,
        decimal? Reasoning,
        decimal? Total,
        CostStatus Status,
        string PriceTableVersion);

    public readonly record struct RunesvanerError(
        string Type,
        string? MessageHash,
        string? StackHash,
        BillingStatus BillingStatus);

    public readonly record struct RunesvanerRequestResult(
        RequestStatus Status,
        long DurationUs,
        long? TtftUs,
        int Attempt = 1,
        string? ResponseModel = null,
        RunesvanerStreamStats? Stream = null,
        RunesvanerRateLimit? RateLimit = null);   // shipped shape

    public sealed record RunesvanerRateLimitField(
        string Name,          // header name as the provider spelled it, lowercased
        long? Numeric,
        TimeSpan? Duration,
        string? Text);        // kept when the value is not a number: a claim field is evidence too

    public sealed record RunesvanerRateLimit
    {
        public IReadOnlyList<RunesvanerRateLimitField> Fields { get; init; }
        public TimeSpan? RetryAfter { get; init; }
        public bool Throttled { get; }
        public bool HasValues { get; }
        public bool TryRemainingFraction(out double? fraction, out string tier);
        public static RunesvanerRateLimit? FromHeaders(IEnumerable<KeyValuePair<string, string?>> headers);
        public static bool IsRateLimitName(string name);
    }

    // Evidence an integration learns after the scope opened. Default-implemented, so a recorder written before a
    // member existed keeps compiling; members added since the sketch: RecordRetry, RecordTag, RecordRateLimit.
    public interface IRunesvanerEvidenceSink
    {
        void RecordRetry(int statusCode, TimeSpan? retryAfter, TimeSpan waited, long failedAtOffsetUs, bool mayBeBilled);
        void RecordTag(string key, string value);
        void RecordRateLimit(RunesvanerRateLimit rateLimit) { }
    }

    // A third-party sink that cannot carry the extra members overrides the two-argument completion instead:
    //     run.Complete(new RunesvanerRequestResult(..., RateLimit: limit));
    // that path exists because the default interface implementation cannot store what it never saw.

    public enum SegmentMeasurement
    {
        Stopwatch,
        HttpDiagnostic,
        Derived,
        Residual
    }

    public enum UsageSource { Provider, Estimated, Mixed }

    public enum RequestStatus { Ok, Error, Cancelled, Timeout }

---

## 6. Storage extensions

    namespace Runesvaner.Storage;

    public interface IRunesvanerStore
    {
        ValueTask WriteAsync(
            RunesvanerEvent evt,
            CancellationToken cancellationToken = default);

        ValueTask FlushAsync(CancellationToken cancellationToken = default);
    }

    public interface IRunesvanerQueryStore
    {
        ValueTask<RunesvanerSession?> GetSessionAsync(string sessionId, CancellationToken ct = default);
        ValueTask<IReadOnlyList<RunesvanerRequestSummary>> QueryRequestsAsync(
            RunesvanerRequestQuery query,
            CancellationToken ct = default);
        ValueTask<RunesvanerRequestDetail?> GetRequestAsync(string requestId, CancellationToken ct = default);
    }

SQLite implements both (default); JSONL implements write and import (fallback/interchange). Studio depends on `IRunesvanerQueryStore`.

Shipped extension surface (0.3) — storage is supplied, not only selected:

```csharp
RunesvanerOptions.StoreFactory        // Func<IServiceProvider, IRunesvanerStore>?
RunesvanerOptions.QueryStoreFactory   // Func<IServiceProvider, IRunesvanerQueryStore>?

[Flags]
public enum RunesvanerQueryCapabilities
{
    None, Filtering, KeysetPaging, StoragePushdown, Streaming, CostFiltering,
}

public interface IRunesvanerCapabilityAwareQueryStore
{
    RunesvanerQueryCapabilities Capabilities { get; }
}

public interface IRunesvanerStreamingQueryStore
{
    IAsyncEnumerable<RunesvanerRequestRecord> ReadRequestsStreamingAsync(
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken = default);
}

public static class RunesvanerQueryStores
{
    public static RunesvanerQueryCapabilities Capabilities(this IRunesvanerQueryStore store);
    public static IAsyncEnumerable<RunesvanerRequestRecord> ReadAllMatchingAsync(
        this IRunesvanerQueryStore store,
        RunesvanerQueryFilter filter,
        CancellationToken cancellationToken = default);
}

public static class RunesvanerCaptureSources
{
    public const string DatabaseFileName;      // "runesvaner.db"
    public static bool HasSqliteDatabase(string dataPath);
    public static string Describe(string dataPath);            // "sqlite" | "jsonl"
    public static IRunesvanerQueryStore Open(string dataPath);
    public static IReadOnlyList<RunesvanerRequestRecord> ReadAll(string dataPath);
}
```

Rules:

- A store that declares no capabilities is assumed to honour **filtering only**. Paging and streaming are never
  assumed: `ReadAllMatchingAsync` reads a single page from an unlabelled store instead of looping on a cursor it
  may be ignoring, which would silently truncate results.
- `RunesvanerQueryFilter.Unbounded` is the explicit "no cap"; an ordinary `Limit` means "at most this many in one
  read", and values below one mean one record.
- `StoreFactory` replaces the `StorageMode` switch. A factory store still sits behind the background writer
  unless `EnableBackgroundWriter` is false, and disposal stays owned by the composition root.
- When `StoreFactory` returns a store that is not a query store and `QueryStoreFactory` is unset,
  `AddRunesvaner` throws rather than falling back to a file reader that would browse a different capture.
- `RunesvanerCaptureSources` is the one rule Studio and the CLI share for deciding whether a data directory is a
  SQLite database or JSONL.

### 6.1 Attribution and estimation

`RunesvanerAttribution.Resolve` merges a decorator configuration with a per-request option bag
(`ChatOptions.AdditionalProperties`), and `ResolveExtensionData` accepts an option bag whose values are
annotated non-null (Semantic Kernel's `PromptExecutionSettings.ExtensionData`) under the same rules: the value
annotation is erased at compile time, so a per-bag overload is not declarable and passing one bag to the other
parameter is a generic-invariance diagnostic. Known keys:

| Key | Effect |
| --- | --- |
| `runesvaner.provider` | provider used for the price lookup |
| `runesvaner.endpoint` | endpoint tag, normalized (query and fragment discarded) |
| `runesvaner.feature` | `feature` tag, which budget thresholds group by |
| `runesvaner.prompt_version` | `prompt_version` tag |
| `runesvaner.tenant` | replaced by a salted, truncated hash in the `tenant_hash` column; the raw value is never stored |
| `runesvaner.user` | same treatment in the `user_hash` column |
| `runesvaner.tag.<name>` | any other low-cardinality tag |

Rules that are part of the contract, not implementation detail:

- **The same keys are read on both sides.** A decorator's `tags` dictionary and a call's option bag go through one
  reader, so `runesvaner.tag.ticket` yields a `ticket` tag wherever it appears. Expanding the prefix only in the bag
  made the same configuration behave differently depending on which API a caller reached.
- **Per-call values win** over decorator configuration, so one decorated client can serve several features.
- **Unrecognized keys are treated differently on the two sides, on purpose.** A decorator tag is stored under the
  name the operator wrote (it is their tag namespace). An unrecognized key in a per-call bag is **dropped**: those
  bags carry model parameters (`temperature`, `max_output_tokens`, a provider's routing hints), and promoting any of
  them to a tag would tie the tag namespace to whatever an SDK passes through and persist values nobody chose to
  capture. Attribution from a call therefore travels through the reserved keys above.

`Runesvaner.VectorData` accepts `provider`, `endpoint`, and `tags` on the decorator
(`AsRunesvaner(...)`), which is the only attribution channel that path has: the shipped
`VectorSearchOptions<TRecord>` exposes `Filter`, `VectorProperty`, `Skip`, `IncludeVectors`, and `ScoreThreshold`
and carries no per-call attribute bag, so per-call attribution on a vector search is unreachable upstream rather
than unimplemented here (issue #53).

The recorder adds `app`, `environment`, and `endpoint` from `RunesvanerOptions` when the caller did not,
defaulting `RunesvanerRequestInfo.Provider` the same way, so an integration that passes no attribution
still produces a priceable record.

`IRunesvanerTokenEstimator` fills token counts a provider omitted. It is off by default
(`RunesvanerOptions.TokenEstimator` is null), an estimate never overwrites a reported count, cached and
reasoning counts are never estimated, and the resulting `usage.source` is `estimated` or `mixed` with the
estimator version recorded in the `tokens.estimator` tag (docs/06-observability-model.md §6).

Shipped shape (0.3): the write and read members are `WriteAsync` / `FlushAsync` and
`ReadRequestsAsync(sessionId, limit)` / `GetRequestAsync` / `ReadSessionsAsync`. Paged and filtered
reads take a `RunesvanerQueryFilter`:

```csharp
public sealed record RunesvanerQueryFilter
{
    public string? SessionId { get; init; }   // NoSessionKey selects records captured without one
    public string? Status { get; init; }
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public DateTimeOffset? AfterStartedAtUtc { get; init; }   // keyset cursor
    public string? AfterRequestId { get; init; }              // cursor tiebreaker
    public string? Application { get; init; }
    public string? Environment { get; init; }
    public string? Feature { get; init; }
    public string? TenantHash { get; init; }
    public string? TraceId { get; init; }
    public string? ParentRequestId { get; init; }              // one level of an agent tree
    public decimal? MinCost { get; init; }
    public int Limit { get; init; }                           // default 100
}
```

`SessionMatches(stored, requested)` is the single decision for that predicate, used by the in-memory filter and
both storage readers, so the key a session list displays is the key that returns the same rows everywhere;
SQLite re-expresses it in SQL and a parity test holds the two in step.

Ordering is `StartedAtUtc DESC, RequestId DESC`; `Apply` implements the same contract in memory.
`ParentRequestId` matches ordinally - identifiers are never case-folded, because a step's children are looked up
by the identifier the step reported rather than by a user-typed string.
`ReadRequestsAsync(RunesvanerQueryFilter, CancellationToken)` arrives as a default interface member,
so third-party stores keep compiling, and `SqliteRunesvanerStore` overrides it to push every
predicate into one query. `GetSessionAsync` and `RunesvanerRequestSummary` from the sketch above
remain open work; `ReadSessionsAsync` covers the session list for now.

A third-party implementation can be measured against the same contract the built-in stores are: one shared
conformance suite runs every backend through the same assertions (`docs/12-testing-and-benchmarks.md` §5.3), with
`RunesvanerQueryFilter.Apply` as the oracle. Declaring a capability you do not honour is a bug that suite catches;
declaring nothing leaves only filtering trusted.

---

## 7. Price table extensions

    namespace Runesvaner.Abstractions;

    public interface IPriceTableProvider
    {
        ValueTask<PriceTable> GetAsync(
            string provider,
            string model,
            CancellationToken cancellationToken = default);

        string Version { get; }
    }

    public sealed record PriceTable(
        string Version,
        string Currency,
        IReadOnlyDictionary<string, PriceEntry> Entries,
        string? Source,
        DateTimeOffset? RetrievedAt,
        string? PricingModel);          // per_token | per_image | per_char | tiered

    public sealed record PriceEntry(
        string Provider,
        string Model,
        decimal InputPerMillion,
        decimal CachedInputPerMillion,
        decimal OutputPerMillion,
        decimal? ReasoningPerMillion,
        IReadOnlyList<PriceTier>? Tiers,
        decimal BatchDiscount,
        bool ReasoningIncludedInOutput,
        RunesvanerModalPricing? Modal); // rates for quantities that are not text tokens

    public sealed record RunesvanerModalPricing(
        decimal? ImagePerMillion,       // per million image tokens
        decimal? PricePerImage,         // per image
        decimal? AudioPerMillion,       // per million audio tokens
        decimal? PricePerSecond,        // per second of audio
        decimal? PricePerCharacter);    // per character, typically speech synthesis

    public enum RunesvanerUnit { Unknown, Tokens, Images, Seconds, Characters }

    public readonly record struct RunesvanerModalUsage(
        long? ImageTokens,
        long? ImageCount,
        long? AudioTokens,
        long? AudioSeconds,
        long? Characters,
        RunesvanerUnit ImageUnit,
        RunesvanerUnit AudioUnit);

    JSON keys per entry, all optional: `imagePerMillion`, `pricePerImage`, `audioPerMillion`,
    `pricePerSecond`, `pricePerCharacter`; table level: `pricingModel`.

Rules:

- When `GetAsync` finds nothing, does it return `null` or throw `PriceNotFoundException`? Design decision: return `PriceLookupResult.NotFound` to avoid exception-based control flow.
- Price tables are immutable; updates are made by replacing the provider.
- User overrides take precedence over built-in entries.

---

## 8. Export extensions

    namespace Runesvaner.Exporters;

    public interface IRunesvanerSink
    {
        ValueTask OnEventAsync(RunesvanerEvent evt, CancellationToken ct = default);
    }

    public interface IRunesvanerExporter
    {
        ValueTask ExportAsync(
            IReadOnlyList<RunesvanerEvent> events,
            CancellationToken ct = default);
    }

- `IRunesvanerSink`: per-event, suitable for real-time forwarding.
- `IRunesvanerExporter`: batched, suitable for OTLP.
- No sink by default; the OTLP package registers an exporter.
- Export failures must not affect business.

---

## 8.5 HTTP transport (implemented)

`RunesvanerHttpHandler` reads quota headers from every response it passes through - both header collections - and
sends them to the active scope with `RecordRateLimitIfSupported`. The transport already sees these headers to
detect a retry, so reading them as evidence adds no request, no parse of the body, and no configuration: parsing is
on as soon as the handler is in the pipeline.

`Retry-After` appears twice, on purpose and for different calls. The retry evidence added in PR #8 records the
directive of a *failed* attempt next to the wait the client actually took, and only exists when something retried
inside the scope. `RunesvanerRateLimit.RetryAfter` records the directive of the response the caller received -
including a 429 that is returned to the application instead of retried, where the retry evidence has nothing to
say. Comparing the two shows an SDK ignoring or extending what the provider asked for.

When no scope is active the work is skipped, so a handler on an unrelated `HttpClient` still allocates nothing.

### 8.6 Handler order and retry visibility (implemented)

Attempt counting works by observing every transmission enter `RunesvanerHttpHandler.SendAsync`. The retry policy
therefore has to sit **outside** the Runesvaner handler (between the client and the handler), so each retry passes
through it again and the failed status, `Retry-After`, the measured wait, and the possible duplicate charge are
all recorded (docs/06-observability-model.md §7.3):

    // Counted: every retry re-enters RunesvanerHttpHandler.
    var retry = new MyRetryHandler { InnerHandler = new RunesvanerHttpHandler(sockets) };
    using var client = new HttpClient(retry);

    // NOT counted: this handler retries internally, so SendAsync sees one send.
    // The same applies to retries SocketsHttpHandler performs itself (for example a reconnect after a reset).
    using var wrong = new HttpClient(new RunesvanerHttpHandler(
        new MyRetryHandler { InnerHandler = sockets }));

SDK retry policies that wrap an `HttpClient` from above (`HttpClientPipelineTransport` and similar) already
satisfy the required order: each SDK retry calls the client, and the client calls the Runesvaner handler again.

When the pipeline cannot be reordered - a retry handler that must stay below this one, or a transport that
retries internally - that handler is the only place that knows an extra transmission happened. It reports the
same evidence the handler would have recorded (this is the public escape hatch, not automatic):

    var failedStartUs = RunesvanerRequestContext.NowMicroseconds();
    // ... first transmission fails with statusCode ...
    var waited = TimeSpan.FromMilliseconds(backoffMs);
    RunesvanerRequestContext.Request?.RecordRetryIfSupported(
        statusCode,
        retryAfter: retryAfterDelta,
        waited,
        failedAtOffsetUs: failedStartUs,
        mayBeBilled: statusCode is 408 or 409 or (>= 500 and <= 599));

`RecordRetryIfSupported` adds the `RetryWait` segment, increments the attempt count, and applies the same
`http.retriedStatus` / `billing.status` tags and duplicate-billing flag as an externally observed retry. A 429
should pass `mayBeBilled: false`; 408, 409, 425, and 5xx pass `true` (docs/14-hidden-requirements.md H-19).

---

## 9. MEAI integration API

    namespace Runesvaner.MicrosoftExtensionsAI;

    public static class RunesvanerChatClientBuilderExtensions
    {
        public static ChatClientBuilder UseRunesvaner(
            this ChatClientBuilder builder,
            Action<RunesvanerOptions>? configure = null);
    }

    public static class RunesvanerEmbeddingBuilderExtensions
    {
        public static EmbeddingGeneratorBuilder<TInput, TEmbedding> UseRunesvaner<TInput, TEmbedding>(
            this EmbeddingGeneratorBuilder<TInput, TEmbedding> builder,
            Action<RunesvanerOptions>? configure = null)
            where TEmbedding : Embedding;
    }

Usage:

    services.AddChatClient(builder => builder
        .UseRunesvaner()
        .UseOpenTelemetry());

    services.AddEmbeddingGenerator(builder => builder
        .UseRunesvaner());

Notes:

- `UseRunesvaner` does not change the `GetService` semantics of `IChatClient`; the decorator must forward `GetService`.
- Both streaming and non-streaming methods must be implemented.
- The decorator forwards `Dispose` to the inner instance.
- Does not capture sensitive fields in `ChatOptions` (such as the API key).
- `RunesvanerEmbeddingGenerator` takes the same content policy as the chat decorator
  (`RunesvanerOptions.BuildContentPolicy`), and `UseRunesvaner()` on an embedding builder applies it. Before that,
  the configured `ContentCapture` reached chat calls and quietly not embedding calls, which made a document set
  look uncaptured in exactly the audits where it matters.
- An embedding batch is captured as one joined prompt (see `docs/09-security-privacy.md` §3.1), recorded before the
  call so a rejected batch still shows what was sent. No response side is stored: the vectors are not text, and
  `embedding.dimensions` / `embedding.count` already describe them.

---

## 10. Semantic Kernel integration (M3)

    namespace Runesvaner.SemanticKernel;

    public static class RunesvanerKernelBuilderExtensions
    {
        public static IKernelBuilder AddRunesvaner(
            this IKernelBuilder builder,
            Action<RunesvanerOptions>? configure = null);
    }

Implementation approach:

- Prefer SK's Filter (Function Invocation Filter) to record tool calls.
- Chat is still recorded via MEAI middleware to avoid duplication.
- If the SK version does not support filters, use a decorator.

Per-call attribution (implemented): the decorator reads `PromptExecutionSettings.ExtensionData` through
`RunesvanerAttribution.ResolveExtensionData`, so `runesvaner.feature`, `runesvaner.prompt_version`,
`runesvaner.tenant`, `runesvaner.user`, `runesvaner.provider`, `runesvaner.endpoint`, and `runesvaner.tag.*` keys
set on a kernel's execution settings behave as they do on `ChatOptions.AdditionalProperties` — per-call values win
over the decorator's configuration, tenant and user are replaced by salted hashes before storage, and the endpoint
keeps having its query and fragment discarded.

That entry point exists as a separate method rather than an overload because the two bags differ only in the
nullability annotation of their value type, which the compiler erases: `IDictionary<string, object>` and
`IDictionary<string, object?>` are the same constructed type, so two overloads could not be distinguished, while
passing the kernel's bag to the existing parameter is a generic invariance warning. Copying the pairs into the
nullable-annotated shape is the honest resolution — aliasing the dictionary would allow writing a null into a bag
whose owner promises none — and an option bag is a handful of entries read once per call. A missing or empty bag
short-circuits before the copy, since that is the ordinary case.

---

## 11. VectorData integration (M3)

    namespace Runesvaner.VectorData;

    public static class RunesvanerVectorStoreExtensions
    {
        public static IVectorStore UseRunesvaner(
            this IVectorStore store,
            Action<RunesvanerOptions>? configure = null);
    }

Records:

- collection name (low cardinality)
- top_k
- retrieval duration
- number of returned items
- whether rerank was performed

Does not record:

- vector contents
- document body
- original query (by default)

---

## 12. CLI API (internal)

The CLI does not promise a stable public API, but commands and exit codes are part of the user contract:

| Command | Stability |
| --- | --- |
| `run` / `report` / `top` / `export` / `open` | Stable |
| `doctor` / `pricing` | Stable |
| `index` | Experimental |

---

## 13. Exception contract

| Scenario | Behavior |
| --- | --- |
| Exception during collection | Caught, counted, not thrown |
| Invalid configuration (e.g., negative sampling rate) | `OptionsValidationException` at startup |
| Storage not writable | Warning at startup; circuit breaker at runtime |
| Malformed price table | `InvalidDataException` at startup (if explicitly loaded); otherwise fall back to built-in |
| Studio port already in use | Automatically switch ports; do not throw |
| Export failure | Counted; do not throw |

Principle: **Never throw on the user's code path because of Runesvaner.**

---

## 14. Versioning and compatibility

| Package | Stability | Notes |
| --- | --- | --- |
| `Runesvaner.Abstractions` | High | Models and interfaces; breaking changes require a major version |
| `Runesvaner` | High | Core behavior |
| `Runesvaner.MicrosoftExtensionsAI` | Medium | Affected by the MEAI version |
| `Runesvaner.Storage.*` | Medium | Affected by underlying dependencies |
| `Runesvaner.Exporters.*` | Medium | Affected by OTel |
| `Runesvaner.Cli` | Medium | Commands stable; output format may change |

Rules:

- Public API changes require API review.
- New interface members should prefer default implementations (C# DIM), but AOT/Trim must be verified.
- Experimental APIs use `[Experimental("APERTURE001")]`.
- Do not delete or rename public members in patch versions.

---

## 15. API examples

### 15.1 Minimal integration

    var builder = WebApplication.CreateBuilder(args);

    builder.Services.AddRunesvaner(o =>
    {
        o.ApplicationName = "support-api";
        o.Storage.Path = ".runesvaner";
        o.Content.Capture = ContentCapture.None;
    });

    builder.Services.AddChatClient(chat => chat
        .UseRunesvaner()
        .UseOpenTelemetry());

### 15.2 Manual tags

    using (Runesvaner.BeginScope(new RunesvanerTags
    {
        Feature = "support.answer",
        Tenant = tenantId,
        PromptVersion = "support-v12"
    }))
    {
        var response = await chatClient.GetResponseAsync(messages, options, ct);
        return response.Text;
    }

### 15.3 Custom export

    public sealed class MySink : IRunesvanerSink
    {
        public ValueTask OnEventAsync(RunesvanerEvent evt, CancellationToken ct = default)
        {
            // Forward to an internal system; the sink must guarantee no exceptions, or Runesvaner will catch them
            return ValueTask.CompletedTask;
        }
    }

    services.AddRunesvaner();
    services.AddSingleton<IRunesvanerSink, MySink>();

### 15.4 Custom price table

    services.AddRunesvaner(o =>
    {
        o.Pricing.Mode = PricingMode.BuiltInWithUserOverride;
        o.Pricing.UserPriceTablePath = "pricing/my-prices.json";
    });

### 15.5 Agent turn with tool calls

```csharp
// One record per step, with its children linked underneath it and their durations mirrored onto it.
using var turn = recorder.StartOperation(new RunesvanerRequestInfo(
    RunesvanerOperation.Agent, provider: null, model: null, endpoint: "agent.turn"));

if (turn is not null)
{
    // Wrapped adapters record themselves as children of the turn: no extra call needed.
    await chatClient.GetResponseAsync(messages, options, cancellationToken);

    // Tool bodies run in application code, so they are timed here rather than by a decorator.
    using (turn.StartTool("lookup_order"))
    {
        await tools.RunAsync("lookup_order", cancellationToken);
    }
}
```

`StartOperation` returns null when the step was not recorded, in which case the adapters inside still record
their own requests - just unlinked. The turn's record carries a `tool` segment per invocation plus
`tool.names`/`tool.count` tags; Studio reads one level of the tree with
`GET /api/requests/{turn.RequestId}/children`.

---

## 16. Decision status

D-01–D-25 are all resolved; see `15-decision-log.md`. Directly related to this API:

- D-02: namespace and package prefix use `Runesvaner`.
- D-05: `net10.0`, with contract tests for MEAI 10.x/11.x.
- D-07: libraries default to `StorageMode.Sqlite`; CLI AOT defaults to `Jsonl`; fall back on failure.
- D-13: `ActivitySource` as an optional export mode; no additional Activity is created by default.
- D-17: LTS + latest STS.
- D-20: no commitment to third-party semantic compatibility; OTel GenAI is primary.