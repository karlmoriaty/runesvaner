# Telemetry Data Model and Semantic Conventions

| Field | Value |
| --- | --- |
| Document status | Draft |
| Version | 0.1 |
| Date | 2026-11-25 |
| Audience | Engineering, data, interoperability |
| Related documents | `05-technical-design.md`, `07-api-design.md` |
| Standards reference | OpenTelemetry GenAI Semantic Conventions (Development) |

---

## 1. Design Principles

1. **Align with standards**: fields that can be mapped to `gen_ai.*` use the standard name first.
2. **Extension isolation**: Runesvaner-specific fields uniformly use the `runesvaner.*` prefix and do not pollute the standard namespace.
3. **Low-cardinality metrics**: metric labels do not include high-cardinality values such as request_id, user_id, or prompt_version.
4. **High-cardinality traces**: high-dimensional information lives in span attributes / events and is correlated via trace_id.
5. **Do not guess**: missing usage, price, or time is always marked `unknown` or `estimated`.
6. **Schema versioning**: every event carries a `schema` field; breaking changes bump the major version.
7. **Privacy classification**: fields are labeled `public` / `internal` / `sensitive` and can be filtered by level before export.

---

## 2. Entity Model

    RunesvanerSession
      ├── RunesvanerRequest (1..N)
      │     ├── RunesvanerSegment (0..N)
      │     ├── RunesvanerUsage (0..1)
      │     ├── RunesvanerCost (0..1)
      │     ├── RunesvanerStream (0..1)
      │     ├── RunesvanerRetry (0..N)
      │     └── RunesvanerError (0..N)
      └── SelfMonitorSample (0..N)

| Entity | Description |
| --- | --- |
| Session | One process run or one diagnostic session |
| Request | One logical AI operation (chat / embeddings / tool / vector) |
| Segment | A time interval within a request |
| Usage | Token and multimodal usage |
| Cost | Itemized and total cost |
| Stream | Streaming behavior metrics |
| Retry | One attempt |
| Error | Exception or provider error |

---

## 3. Identifiers and Correlation

| Field | Type | Description |
| --- | --- | --- |
| `runesvaner.session_id` | string (ULID) | Session identifier (optional: a record can be captured before any session is established. Those records aggregate under one bucket whose key doubles as the query value, `RunesvanerQueryFilter.NoSessionKey`, because a stand-in derived per record - a date, say - displays as a session and then selects nothing when clicked) |
| `runesvaner.request_id` | string (ULID) | Request identifier |
| `trace_id` | string (W3C 32 hex) | Aligned with OTel (implemented: captured from `Activity.Current`, stored lowercase on the record, indexed in SQLite, and propagated downstream by `RunesvanerHttpHandler` via `traceparent`) |
| `span_id` | string (W3C 16 hex) | Aligned with OTel |
| `runesvaner.parent_request_id` | string | Agent/tool nesting (implemented: set by `IRunesvanerOperationTrace`, which links a step's children and mirrors their durations onto the step as segments; inherited from the ambient scope when started without one, stored in its own SQLite column, and published as a span attribute only) |
| `runesvaner.attempt` | int | Starts at 1 |
| `runesvaner.schema` | string | For example `runesvaner.event.v1` |

Rationale for ULID: time-sortable, string-safe, and requires no database sequence.

---

## 4. Span Types

| `runesvaner.span.kind` | Corresponding OTel operation | Description |
| --- | --- | --- |
| `request` | — | Runesvaner request root |
| `chat` | `gen_ai.operation.name=chat` | Chat inference |
| `embeddings` | `embeddings` | Embedding |
| `tool` | `execute_tool` | Tool/function call |
| `vector_search` | `retrieval` | Vector search |
| `rerank` | `retrieval` | Reranking |
| `serialize` | — | Serialization |
| `queue` | — | In-app queueing |
| `retry` | — | Retry wait |
| `cache` | — | Cache lookup/write |

> OTel GenAI span naming and operation names are still in Development; M1 freezes the mapping table, see Section 10.

---

## 5. Latency Segmentation Model

### 5.1 Segment Fields

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `kind` | enum | Yes | See Section 5.2 |
| `start_offset_us` | int64 | Yes | Relative to request start |
| `duration_us` | int64 | Yes | Duration |
| `estimated` | bool | Yes | Whether it is an estimate |
| `measurement` | enum | Yes | `stopwatch` / `http_diagnostic` / `derived` / `residual` |
| `lane` | int | No | Parallel grouping, default 0 |
| `status` | enum | No | `ok` / `error` / `cancelled` / `timeout` (implemented: a client or gateway deadline is recorded as `timeout`, not folded into `cancelled` - `RunesvanerCancellation`) |
| `attributes` | map | No | Low-cardinality supplementary information |

### 5.2 Segment Kinds

| `kind` | Start | End | Default measurement |
| --- | --- | --- | --- |
| `queue` | Middleware entry | Start of inner call | stopwatch |
| `auth` | Auth start | Auth end | stopwatch |
| `connect` | Connection start | Connection established | http_diagnostic |
| `tls` | TLS start | TLS complete | http_diagnostic |
| `upload` | Request write start | Request write complete | stopwatch |
| `provider_queue` | Upload complete | First byte | derived (estimated) |
| `ttft` | Request start | First non-empty delta | stopwatch |
| `generation` | First delta | Last delta | stopwatch |
| `tool` | Tool start | Tool end | stopwatch |
| `vector_search` | Retrieval start | Retrieval end | stopwatch |
| `serialize` | Serialization start | Serialization end | stopwatch |
| `retry_wait` | Failure | Next attempt | stopwatch |
| `cache_lookup` | Cache query start | Return | stopwatch |
| `unaccounted` | Residual | — | residual |
| `overlap` | Parallel overlap | — | residual |

### 5.2.0 Producers per kind (implemented)

A kind with no producer is a legend entry that can never light up, and a table of formulas nobody can satisfy.
This states who writes each row, which is also what Studio's per-kind colours are allowed to assume:

| Kind | Written by |
| --- | --- |
| `queue` | `Runesvaner.Http`, from scope open to the first send inside the handler |
| `connect`, `upload`, `provider_queue`, `tls` (probe) | `Runesvaner.Http` |
| `ttft`, `generation`, `embedding` | the MEAI/SK/VectorData decorators |
| `tool` | `IRunesvanerOperationTrace.StartTool` and tool children of a step |
| `rerank` | a rerank child opened inside an agent step |
| `retry_wait` | the recorder, from transport retry evidence (the wait between a failed attempt and its retry) |
| `vector_search` | the VectorData decorator |
| `unaccounted`, `overlap` | derived at completion by `RunesvanerSegmentDerivation`, stored by the recorder |
| `serialize`, `auth`, `cache_lookup` | **application code only**, through `IRunesvanerRequest.RecordSegment` - this library cannot see a serializer, a token fetch, or its own cache from outside |

The last row is the honest answer to "the legend has entries that never appear": the kinds stay (an application that
wraps a token refresh has somewhere to put it), and the interface is responsible for the distinction between "no
data" and "no instrumentation", which is what §5.4 asks of it. `ttfb` is not in this table because nothing produces
it yet - the field exists on the stream stats and has no writer, and the transport-level evidence member it needs is
filed separately rather than back-filled from token timing, which would be a different quantity wearing its name.

### 5.2.1 Measured sources (M2, 2026-11-27)

| Segment | Producer | Measurement |
| --- | --- | --- |
| `queue` | `RunesvanerHttpHandler` entry offset | stopwatch |
| `connect` | `SocketsHttpHandler.ConnectCallback` (DNS + TCP) | stopwatch |
| `tls` | Optional TLS probe (`enableTlsProbe: true`) | estimated/derived from certificate-validation timing; off by default |
| `upload` | Request content serialization wrapper | stopwatch |
| `provider_queue` | Response-header wait | stopwatch (measured, not estimated) |
| `ttft` | MEAI decorator, first non-empty delta | stopwatch |
| `generation` | Response-stream EOF wrapper | stopwatch |

`RunesvanerRequestContext` (AsyncLocal) correlates HTTP callbacks with the active recorder request. TLS has no public completion hook; the opt-in probe records an estimated/derived TLS segment from TCP completion to the certificate-validation callback and is disabled by default.

### 5.3 Formulas

- `ttfb = first_byte_ts - request_start_ts`
- `ttft = first_non_empty_delta_ts - request_start_ts`
- `generation = last_delta_ts - first_non_empty_delta_ts`
- `provider_queue = ttfb - upload_complete_ts` (includes network RTT, estimated)
- `itl_i = delta_ts_i - delta_ts_{i-1}`
- `tps = output_tokens / generation_seconds`
- `overlap = sum(parallel durations) - union(parallel intervals)`
- `unaccounted = total_duration - union(all non-residual intervals)`

### 5.3.1 Residual and overlap (implemented)

`RunesvanerSegmentDerivation.Measure` owns the arithmetic of §5.3 and the recorder stores its result in the record
when a request has at least one segment: one `unaccounted` row per interval no segment covers (marked
`measurement: residual`, `estimated: true`) and one `overlap` row per interval where two or more segments were in
flight at once (`measurement: derived`, with `lane` carrying the concurrency count). Storing them rather than
recomputing per view is what keeps the record, the Studio waterfall, the CLI report, and a JSONL export opened a
month later describing the same call - the same reason `provider_queue` and `retry_wait` are written and not
re-derived.

Two rules that are easy to get wrong and are asserted by tests:

- **A gap at the start is a gap.** The sweep begins at zero rather than at the first segment, so a request whose
  first measured interval starts 400µs in reports those 400µs instead of hiding them.
- **Touching is not overlapping.** Segments that meet at an instant (upload ends where provider-queue begins)
  produce no overlap row; only real simultaneity does. Overlap is reported as the interval and the concurrency,
  never as a scalar smuggled into a bar.

A record with **no** segments gains nothing. "Nothing was instrumented" and "everything is unexplained" are
different facts, and Studio renders the first as an empty waterfall on purpose; turning it into a full-width grey
bar would claim a measurement that never happened.

### 5.4 Display Rules

- The sum of segments ≠ total elapsed time is normal.
- If `abs(unaccounted) > 5%`, the UI shows and explains the discrepancy.
- `estimated` segments use diagonal hatching + dashed lines; the tooltip explains the measurement method.
- Parallel segments use lanes; do not simply add parallel time together.

---

## 6. Usage Model

| Field | Type | Description |
| --- | --- | --- |
| `gen_ai.usage.input_tokens` | int | Input tokens |
| `gen_ai.usage.output_tokens` | int | Output tokens |
| `runesvaner.usage.cached_input_tokens` | int | Cached input |
| `runesvaner.usage.reasoning_tokens` | int | Reasoning tokens (must be labeled if overlapping with output) |
| `runesvaner.usage.image_tokens` | int | Image tokens |
| `runesvaner.usage.audio_tokens` | int | Audio tokens |
| `runesvaner.usage.source` | enum | `provider` / `estimated` / `mixed` |
| `runesvaner.usage.estimated` | bool | Whether any part is estimated |

Rules:

- Prefer usage returned by the provider.
- When missing, if local token estimation is enabled, mark `estimated=true` and the `estimator` version. (implemented: `IRunesvanerTokenEstimator`, `RunesvanerOptions.TokenEstimator`, tag
  `tokens.estimator`; estimated counts never replace provider-reported counts, and cached/reasoning are
  never estimated)
- Do not add `reasoning_tokens` and `output_tokens` together; record them according to provider semantics.
- Cached tokens are a subset of input and do not additionally increase total input.

---

## 7. Cost Model

### 7.1 Fields

| Field | Type | Description |
| --- | --- | --- |
| `runesvaner.cost.currency` | string | Default `USD` |
| `runesvaner.cost.input` | decimal | Non-cached input cost |
| `runesvaner.cost.cached_input` | decimal | Cached input cost |
| `runesvaner.cost.output` | decimal | Output cost |
| `runesvaner.cost.reasoning` | decimal | Reasoning cost |
| `runesvaner.cost.total` | decimal | Total |
| `runesvaner.cost.status` | enum | `known` / `partial` / `unknown` |
| `runesvaner.cost.price_table_version` | string | Price table version |
| `runesvaner.cost.price_entry_id` | string | Matched price entry |
| `runesvaner.cost.discounts` | map | Batch/cache/other discounts |

### 7.2 Calculation

    non_cached_input = max(0, input_tokens - cached_input_tokens)
    input_cost = non_cached_input * input_price / 1_000_000
    cached_cost = cached_input_tokens * cached_price / 1_000_000
    output_cost = output_tokens * output_price / 1_000_000
    reasoning_cost = reasoning_tokens * reasoning_price / 1_000_000
    image_cost = image_tokens * image_per_million / 1_000_000      # or image_count * price_per_image
    audio_cost = audio_tokens * audio_per_million / 1_000_000       # or audio_seconds * price_per_second
    character_cost = characters * price_per_character
    total = input_cost + cached_cost + output_cost + reasoning_cost + image_cost + audio_cost + character_cost

- Tiered pricing: accumulate by interval; do not repeat at interval boundaries.
- Batch discount: applied after itemization.
- Precision: `decimal`, stored with 6 decimal places; displayed with 4.
- Rounding: `MidpointRounding.ToEven` (pending confirmation in D-08).
- Unknown: `total = null`, `status=unknown`; do not display 0.

### 7.3 Status Matrix

| Situation | status | total |
| --- | --- | --- |
| Model known, usage complete | known | numeric |
| Model known, some usage missing | partial | numeric (missing items marked null) |
| Model unknown | unknown | null |
| Price table missing | unknown | null |
| Retry billing unclear | known/partial + `billing.status=unknown` | numeric + warning | (implemented: the HTTP handler proves a retry happened by observing a second send in the same scope after
a 408/409/425/429/5xx, records a `RetryWait` segment for the measured gap, sets the `runesvaner.attempt` count and
`billing.status` of `not_billed` (rate-limit rejection, generation never ran) or `unknown` (server error or
timeout, which may have completed), and flags `PossibleDuplicateBilling` only for the unknown case, where the extra spend is reported in the
reconciliation instead of being added to a recorded total that the provider never billed. A 429 retry
counts as an attempt but never as duplicate billing, and two successful calls in one scope — a tool loop — count
as one attempt. A retry is identified by the second send rather than by a `Retry-After` header, so a sub-second
backoff still counts; the delay the provider asked for is kept separately as `http.retryAfter`, beside the
interval that was actually waited. This requires the retry policy to sit outside `RunesvanerHttpHandler`
(so each retry re-enters it); retries hidden inside a handler below it, or performed internally by
`SocketsHttpHandler`, must be reported through `RecordRetryIfSupported` as described in
docs/07-api-design.md §8.6.)

---

## 8. Streaming Model

| Field | Type | Description |
| --- | --- | --- |
| `runesvaner.stream.ttft_us` | int64 | First token |
| `runesvaner.stream.ttfb_us` | int64 | First byte (if available) |
| `runesvaner.stream.chunk_count` | int | Number of chunks |
| `runesvaner.stream.itl_p50_us` | int64 | Inter-token latency P50 |
| `runesvaner.stream.itl_p95_us` | int64 | Inter-token latency P95 |
| `runesvaner.stream.tokens_per_second` | double | Output rate; null when output usage is unavailable |
| `runesvaner.stream.itl_estimated` | bool | ITL is derived from chunk gaps, not token timestamps |
| `runesvaner.stream.cancelled` | bool | Whether cancelled |
| `runesvaner.stream.interrupted` | bool | Whether abnormally interrupted |
| `runesvaner.stream.finish_reason` | string | Provider finish reason |

Rules:

- TTFT only counts the first **non-empty** delta.
- Empty deltas (role-only, heartbeat) do not count.
- If the provider does not supply per-token output and only chunks, `tps` is estimated by chunk and marked `estimated`.
- Cancellation and timeout are separate: `cancelled=true` + `error.type=timeout` can coexist.

---

## 9. Metrics

Meter: `Runesvaner.AI`

| Metric | Type | Unit | Labels |
| --- | --- | --- | --- |
| `runesvaner.ai.requests` | Counter | `{request}` | operation, provider, model, status |
| `runesvaner.ai.request.duration` | Histogram | `s` | operation, provider, model |
| `runesvaner.ai.ttft` | Histogram | `s` | operation, provider, model |
| `runesvaner.ai.tokens` | Counter | `{token}` | token.type (input/output/cached/reasoning/image/audio), provider, model |
| `runesvaner.ai.cost` | Counter | `{usd}` | provider, model, cost.status |
| `runesvaner.ai.retries` | Counter | `{retry}` | provider, model, error.type |
| `runesvaner.ai.cache.hits` | Counter | `{hit}` | operation, provider, model, status (implemented: one per record whose cached input tokens were greater than zero, so the rate is comparable with `runesvaner.ai.requests`) |
| `runesvaner.ai.vector.search.duration` | Histogram | `s` | operation, provider, model, status (implemented: recorded from each `vector_search` segment; the collection name stays a span attribute because it is high cardinality) |
| `runesvaner.ai.tool.duration` | Histogram | `s` | operation, provider, model, status (implemented: recorded from each `tool` segment, which an agent step now produces through `IRunesvanerOperationTrace.StartTool`; names are recorded as tags on the step, never as a label, because tool names are arbitrary application strings - see §9.2) |
| `runesvaner.ai.ratelimit.remaining_fraction` | Histogram | `{fraction}` | operation, provider, model, status (implemented: one point per request whose response paired a limit with its remaining allowance for the same tier. The tier name stays a span attribute - providers add tiers without notice, and each one would be a new time series) |
| `runesvaner.collector.queue.length` | ObservableGauge | `{item}` | — (implemented: created only when a `RunesvanerSelfMonitor` is attached, so an unwired pipeline publishes nothing) |
| `runesvaner.collector.dropped` | Counter | `{event}` | reason |
| `runesvaner.collector.write.duration` | Histogram | `s` | store (implemented; renamed from the planned `flush.duration`, because what is measured is the latency of one record reaching a store — flushing is a no-op for the JSONL and SQLite stores and a bounded drain for the background writer, so the old name promised a quantity that does not exist) |

### 9.1 Buckets

Implemented: `Create()` attaches these boundaries to the two histograms through `AddView`, so a collector
reached through this exporter buckets latency the way this document specifies instead of using SDK defaults.
Exemplars are not configured because the pinned OpenTelemetry version exposes no exemplar filter; metrics are
recorded inside the activity scope, so a collector that supports exemplars still has a parent to attach.

Request duration: `[0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60]` (consistent with GenAI recommendations).

TTFT: `[0.01, 0.025, 0.05, 0.1, 0.2, 0.4, 0.8, 1.6, 3.2, 6.4, 12.8]`.

### 9.2 High-Cardinality Rules

Prohibited as metric labels (enforced: metric labels come from a separate builder that carries only
operation, provider, model, status, and the per-metric dimensions; the identifiers below stay on spans, and a
test asserts they never reach a measurement):

- `request_id`, `trace_id`, `session_id`
- `user_id`, `tenant_id` (raw values)
- `prompt_version`
- `error.message`
- Raw URLs, prompt text

Allowed: `provider`, `model`, `operation`, `status`, `error.type`, `token.type`, `tool.name` (if cardinality is controllable; in practice adapters record tool names as tags, so the label stays unpopulated unless an application opts in).

---

### 9.3 OTLP endpoint routing

`RunesvanerOpenTelemetryExporter.Create()` registers a trace and a metric exporter. With
`OtlpExportProtocol.HttpProtobuf` the OTLP exporter uses the configured path verbatim, so the two
signals cannot share one URL. The configured endpoint is resolved per signal:

| Configured `Endpoint` | Traces are posted to | Metrics are posted to |
| --- | --- | --- |
| `http://col:4318` | `/v1/traces` | `/v1/metrics` |
| `http://col:4318/v1/traces` | `/v1/traces` | `/v1/metrics` |
| `http://col:4318/otlp/v1/metrics` | `/otlp/v1/traces` | `/otlp/v1/metrics` |
| `http://col:4318/gateway` | `/gateway` for both (explicit rewrite) | |

gRPC endpoints keep their path untouched, because gRPC carries the signal in the service method.

Ambient `OTEL_*` variables still apply: a host that sets `OTEL_TRACES_SAMPLER=always_off` drops
Runesvaner spans before they reach the exporter. Respect for that setting is deliberate, so an
operator can turn collection off globally; callers that must emit regardless should pass their own
`ActivitySource` to the exporter constructor. End-to-end tests pin the sampler for this reason.
### 9.4 Rate-limit evidence (implemented)

A quota reading is stored on the record as `RateLimit`, alongside the call it describes:

| Member | Meaning |
| --- | --- |
| `Fields` | Every recognized quota header, under the name the provider sent, with a parsed number, interval, or the text as written |
| `RetryAfter` | The `Retry-After` directive, in seconds or resolved from an HTTP-date |
| `Throttled` | Some reported allowance had reached zero |
| `TryRemainingFraction` | The ratio for the first tier whose limit and remaining values were both present |

Rules worth stating because the alternatives are worse:

- Fields are **not** folded into one limit/remaining pair. OpenAI separates request and token quota, Anthropic
  separates input and output tokens, and a single number would describe no window the provider actually imposed.
  The ratio in §9's histogram is therefore computed per tier and labels the tier only on the span.
- Text values are kept rather than dropped. Anthropic's claim fields (`anthropic-ratelimit-unified`,
  `...-representative-claim`) are not numbers, and they are the only part of the response that explains a
  rejection.
- Absolute deadlines are stored as the distance from the response plus the original string, because a dashboard
  compares intervals while a reader needs to check what the provider actually said.
- `Throttled` means "an allowance reached zero", never "this request failed": a zero remaining value with a 200 is
  the call before the rejection, which is the case an operator most wants to see ahead of it.
- Parsed numbers are stored by default; untouched header strings require the §3.3 allowlist. That split is what
  lets the evidence be on while §6.2 of the privacy document keeps originals out.


## 10. Mapping to OTel GenAI

| Runesvaner | OTel GenAI (Development) | Notes |
| --- | --- | --- |
| `runesvaner.span.kind=chat` | `gen_ai.operation.name=chat` | Span name pending semconv freeze |
| `provider` | `gen_ai.provider.name` | Use standard enums |
| `request_model` | `gen_ai.request.model` | Exact request name |
| `response_model` | `gen_ai.response.model` | Response name |
| `input_tokens` | `gen_ai.usage.input_tokens` | |
| `output_tokens` | `gen_ai.usage.output_tokens` | |
| `cached_input_tokens` | `gen_ai.usage.cache_read.input_tokens` | Implemented; the earlier `runesvaner.usage.cached_input_tokens` spelling was a divergence from the convention |
| `reasoning_tokens` | `gen_ai.usage.reasoning.output_tokens` | Implemented; reasoning is an output-side cost in the conventions, and the overlap rule of §6 still applies |
| `image_tokens`, `image_count` | no standard field | `runesvaner.usage.image_*`, unit travels with the value |
| `audio_tokens`, `audio_seconds` | no standard field | `runesvaner.usage.audio_*`; semconv has no per-second field yet |
| `finish_reason` | `gen_ai.response.finish_reasons` | Implemented as a single-element array, as the convention specifies |
| `error.type` | `error.type` | Implemented: the retried HTTP status when the transport recorded one, otherwise the request status; the span status is set to error for a failed record |
| `server.address` | `server.address` | Implemented from the recorded endpoint, whose query string is discarded before storage |
| `server.port` | `server.port` | Implemented; omitted when it matches the scheme default |
| `runesvaner.*` | Custom attributes | Not mapped to standard names |

Risks:

- GenAI semconv is still Development; fields may be renamed.
- Exemplars cannot be enabled with the pinned OpenTelemetry version (no exemplar filter is exposed), so a
  metric-to-trace link is not available yet even though metrics are recorded inside the activity scope.
- `runesvaner.ai.tool.duration` carries no `tool.name` label. Tool names are recorded as tags on the step
  (`tool.names`, `tool.requested.names`), which keeps the histogram's cardinality bounded while a span or a
  Studio request still shows which tool was slow.
- The mapping table is frozen at M1; every semconv upgrade requires a compatibility review.
- Do not disguise Runesvaner extension fields as standard fields.

---

## 11. Event Format

### 11.1 Envelope

    {
      "schema": "runesvaner.event.v1",
      "session_id": "01JQ8Z3K7M9X2V4N6P8R0T2W4Y",
      "event_id": "01JQ8Z3K7M9X2V4N6P8R0T2W4Z",
      "type": "request.end",
      "timestamp": "2026-11-25T14:30:12.3456789Z",
      "monotonic_ns": 1234567890123,
      "payload": { }
    }

### 11.2 Event Types

| `type` | Trigger | Key payload |
| --- | --- | --- |
| `session.start` | Session start | app, environment, version, os |
| `request.start` | Request start | operation, provider, model, tags |
| `segment` | Segment complete | kind, offset, duration, estimated |
| `stream.first_byte` | First byte | offset |
| `stream.first_token` | First token | offset, chunk_index |
| `stream.chunk` | Each chunk | offset, length, index |
| `usage` | Usage determined | input, output, cached, reasoning, image, audio, characters |
| `cost` | Cost calculated | breakdown, status, price_version |
| `retry` | Retry | attempt, error, backoff |
| `error` | Error | type, message_hash, stack_hash |
| `request.end` | Request end | status, total_duration, links |
| `self.monitor` | Periodic sampling | queue, dropped, flush |
| `session.end` | Session end | request_count, size |

### 11.3 Full Example (request.end)

    {
      "schema": "runesvaner.event.v1",
      "session_id": "01JQ8Z3K7M9X2V4N6P8R0T2W4Y",
      "event_id": "01JQ8Z3K7M9X2V4N6P8R0T2W50",
      "type": "request.end",
      "timestamp": "2026-11-25T14:30:20.8456789Z",
      "monotonic_ns": 8434567890123,
      "payload": {
        "request_id": "01JQ8Z3K7M9X2V4N6P8R0T2W4Z",
        "trace_id": "4bf92f3577b34da6a3ce929d0e0e4736",
        "span_id": "00f067aa0ba902b7",
        "operation": "chat",
        "provider": "openai",
        "request_model": "gpt-5",
        "response_model": "gpt-5-2026-08",
        "status": "ok",
        "duration_us": 8430000,
        "ttft_us": 2400000,
        "segments": [
          {"kind":"connect","start_offset_us":120000,"duration_us":80000,"estimated":false,"measurement":"http_diagnostic","lane":0},
          {"kind":"tls","start_offset_us":200000,"duration_us":150000,"estimated":false,"measurement":"http_diagnostic","lane":0},
          {"kind":"upload","start_offset_us":350000,"duration_us":220000,"estimated":false,"measurement":"stopwatch","lane":0},
          {"kind":"provider_queue","start_offset_us":570000,"duration_us":1900000,"estimated":true,"measurement":"derived","lane":0},
          {"kind":"ttft","start_offset_us":0,"duration_us":2400000,"estimated":false,"measurement":"stopwatch","lane":0},
          {"kind":"generation","start_offset_us":2400000,"duration_us":3100000,"estimated":false,"measurement":"stopwatch","lane":0},
          {"kind":"tool","start_offset_us":5500000,"duration_us":400000,"estimated":false,"measurement":"stopwatch","lane":1},
          {"kind":"serialize","start_offset_us":8100000,"duration_us":200000,"estimated":false,"measurement":"stopwatch","lane":0},
          {"kind":"unaccounted","start_offset_us":8300000,"duration_us":130000,"estimated":false,"measurement":"residual","lane":0}
        ],
        "usage": {
          "input_tokens": 12400,
          "output_tokens": 900,
          "cached_input_tokens": 8000,
          "image_tokens": 768,
          "audio_seconds": null,
          "reasoning_tokens": 600,
          "source": "provider"
        },
        "cost": {
          "currency": "USD",
          "input": 0.0055,
          "cached_input": 0.0010,
          "image": 0.0015,
          "audio": null,
          "characters": null,
          "output": 0.0090,
          "reasoning": 0.0060,
          "total": 0.0215,
          "status": "known",
          "price_table_version": "2026-11-01"
        },
        "tags": {
          "runesvaner.feature": "support.answer",
          "runesvaner.tenant_hash": "7f3a9c",
          "runesvaner.prompt_version": "support-v12",
          "runesvaner.attempt": 2
        }
      }
    }

> Amounts in the example are illustrative and do not represent real prices.

---

## 12. Privacy Classification

| Level | Example fields | Exported by default |
| --- | --- | --- |
| `public` | model, provider, duration, token count | Yes |
| `internal` | feature, tenant_hash, prompt_version | Yes (hashed) |
| `sensitive` | prompt, completion, user_id, raw URL | No |
| `secret` | Authorization, api-key, cookie | Never collected — unreachable by configuration, see §3.3 |
| `internal` | `header.request.<name>`, `header.response.<name>` | Only when the name is allowlisted, and after scrubbing and the length bound |

Rules:

- `sensitive` fields are recorded only when `ContentCapture.Full`.
- Run `IRunesvanerContentRedactor` before export (implemented earlier than the requirement: the redactor runs at capture time through `RunesvanerContentPolicy.Redactor`, so recognized secrets never reach the store in the first place. The version that produced a capture is recorded on the record itself as `content.redactorVersion`, which Studio's request detail returns; the OTLP exporter does not carry content text or hashes, so nothing here widens the export surface).
- Logs, exception messages, and HTTP headers must never contain `secret`.
- Collected headers are scrubbed by `IRunesvanerContentRedactor` like any other stored text, so an allowlisted
  custom header that happens to carry a token does not become a leak. The classification of the name is decided
  by the denylist, not by the operator's intent.

---

## 13. Schema Evolution

| Change | Version policy |
| --- | --- |
| Adding an optional field | Minor version (1.1) |
| Adding an enum value | Minor version; consumers must tolerate it |
| Renaming/deleting a field | Major version (2.0); provide a migrator |
| Semantic change | Major version + documentation |
| Renaming a metric | Major version; dual-write for one cycle |

Consumer rule: ignore unknown fields; degrade unknown enum values to `unknown`.

---

## 14. Decision Status

D-01–D-25 are all resolved; see `15-decision-log.md`. Directly related to this model:

- D-07: SQLite default for libraries/in-app; JSONL default for CLI AOT.
- D-08: built-in price table + user overrides; decimal + ToEven; USD.
- D-13: OTel is for mapping and optional export; no additional Activities are created by default.
- D-14: 100% locally, 10% recommended in production; tail sampling in M3.
- D-20: no commitment to third-party semantic compatibility; OTel GenAI is primary.