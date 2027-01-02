<div align="center">

<img src="https://karlmoriaty.github.io/runesvaner/assets/readme-banner.svg" alt="Runesvaner — see every millisecond and every cent of an AI request" width="860" />

<br /><br />

[![CI](https://github.com/karlmoriaty/runesvaner/actions/workflows/ci.yml/badge.svg)](https://github.com/karlmoriaty/runesvaner/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-Apache--2.0-c8963e?style=flat)](LICENSE)
<!-- status-badges:start -->
[![Version](https://img.shields.io/badge/version-0.3.0--alpha.2-222a33?style=flat)](#status-and-roadmap)
<!-- status-badges:end -->
[![Docs](https://img.shields.io/badge/docs-online-222a33?style=flat)](https://karlmoriaty.github.io/runesvaner/)

<sub>English · <a href="docs/zh-Hans/README.md">简体中文（legacy）</a></sub>

**[Why](#why-runesvaner) · [What you see](#what-you-see) · [Quick start](#quick-start) · [Packages](#packages) · [Architecture](#architecture) · [Docs](#documentation) · [Roadmap](#status-and-roadmap)**

</div>

---

**Runesvaner** is an in-process performance and cost profiler for .NET AI applications. It breaks a single LLM call, embedding request, or vector search into an explainable **latency waterfall** and a **cost ledger** — built to stay local-first and to survive Native AOT and trimming.

<!-- status:start -->
> **Preview** — version `0.3.0-alpha.2`, 10 packages, 459 test cases. M1–M2 are complete and the M3 code scope is implemented. NuGet preview publication is deferred by the owner, so build from source for now.
<!-- status:end -->

## Why Runesvaner

General APM tells you *this span is slow*. Runesvaner tells you *which segment, which cost line, and what to change next*.

| Question | What Runesvaner shows |
| --- | --- |
| A RAG request takes 8 seconds. Where did it go? | Time split across embedding, vector search, network, provider queue, TTFT, generation, serialization, and retries. |
| The monthly LLM bill tripled. What caused it? | Cost attributed by feature, tenant, model, prompt version, provider, and endpoint. |
| Streaming feels slow. Is it connect, upload, queueing, or the first token? | Separate connect, upload, provider-queue, and TTFT measurements, plus inter-token latency and tokens/s. |
| Did retries double-bill us? Did prompt caching actually save anything? | Attempt counts, `retry_wait`, `billing.status`, provider request IDs, and cache-aware cost lines. |
| It ships with Native AOT. Do the diagnostics still work? | AOT-compatible core libraries, an AOT CLI, and optional OTLP export for everything else. |

## What you see

<p align="center">
  <img src="https://karlmoriaty.github.io/runesvaner/assets/latency-waterfall.svg" alt="Illustrative Runesvaner latency waterfall and cost ledger" width="860" />
</p>

<p align="center"><sub>Illustrative values. Unmeasurable spans are recorded as <code>estimated</code> — never presented as exact.</sub></p>

**Recorded latency segments**

`Queue` · `Auth` · `Connect` · `TLS` · `Upload` · `Provider queue` · `TTFT` · `Generation` · `Tool` · `Vector` · `Serialization` · `Retry` · `Unaccounted`

| Area | What you get |
| --- | --- |
| **Latency waterfall** | One explainable timeline per request, from queueing to generation, with measured and `estimated` spans kept distinct. |
| **Cost ledger** | Input, output, cached, and reasoning tokens, plus image, audio, and character quantities in the unit the provider bills. Versioned price tables, cache and batch discounts, and retry duplicate-billing checks. |
| **Streaming analysis** | TTFT, inter-token latency (P50/P95), tokens/s, chunk stats, interruption, cancellation, and partial responses. |
| **Attribution and budgets** | Tenant/user hashes, feature, prompt version, provider, and endpoint; head and tail sampling; request/session/feature budgets with alerts. |
| **Interoperability** | Microsoft.Extensions.AI chat and embedding decorators, Semantic Kernel, Microsoft.Extensions.VectorData, outbound HTTP segments, and an optional OpenTelemetry exporter. |
| **Local-first and AOT** | SQLite default for libraries, JSONL default for the AOT CLI; no prompt or completion content by default; `IsAotCompatible` core libraries and a Native AOT CLI. |

### What it is not

- Not a general CPU or memory profiler — it does not replace `dotnet-trace` or PerfView.
- Not a replacement for Langfuse or Phoenix — it is a .NET-side profiler that can feed them over OTLP.
- Not an LLM evaluation or prompt-experiment platform.
- Not a proxy or gateway — it never forwards or rewrites requests.
- It does not capture prompt content by default, and it never uploads silently.

## Quick start

**Requirements:** .NET SDK `10.0.404+` · Windows 10/11 or Linux (macOS is a non-goal) · Node.js 24 for the Studio UI only.

> **No NuGet install yet.** Preview publication is deferred, so reference the projects from a clone. Every packable project in the solution is versioned `0.3.0-alpha.2`.

```bash
git clone https://github.com/karlmoriaty/runesvaner.git
cd runesvaner
dotnet build Runesvaner.sln -c Release
dotnet test Runesvaner.sln -c Release
```

### Run a sample in 60 seconds

No API key needed — every sample uses a local mock provider.

```bash
dotnet run --project samples/Runesvaner.Sample.Console -c Release
dotnet run --project samples/Runesvaner.Sample.Rag -c Release
dotnet run --project samples/Runesvaner.Sample.Streaming -c Release

dotnet run --project src/Runesvaner.Cli -c Release -- report
dotnet run --project src/Runesvaner.Cli -c Release -- costs
```

`report` reads `.runesvaner/sessions/*.jsonl` and prints request count, model, duration, TTFT, cost, and status.

### Try a real provider

The samples above never touch the network. To record one real OpenAI-compatible request (OpenAI, DeepSeek, Qwen, Kimi, a gateway, ...):

```bash
export RUNESVANER_API_KEY="..."          # required
export RUNESVANER_MODEL="gpt-5-mini"     # required; the model id your endpoint expects
export RUNESVANER_BASE_URL="https://api.openai.com/v1/"   # default; any OpenAI-compatible base URL
export RUNESVANER_PROVIDER="azure-openai" # price-table provider (default openai)
dotnet run --project samples/Runesvaner.Sample.RealProvider -c Release
```

The built-in price snapshot covers six models (Anthropic and Azure OpenAI; see [pricing/README.md](pricing/README.md)). Any other model stays explicitly `Unknown` — never `0` — until you point `RUNESVANER_PRICE_TABLE` at a JSON price table.

<details>
<summary><b>All samples</b></summary>

| Sample | Demonstrates |
| --- | --- |
| `Runesvaner.Sample.Console` | Minimal recording with a mock chat client |
| `Runesvaner.Sample.Rag` | Embedding, vector search, and generation in one RAG flow |
| `Runesvaner.Sample.Streaming` | TTFT, inter-token latency, and tokens/s from streamed chunks |
| `Runesvaner.Sample.Agent` | One agent turn as a parent record with tool segments and linked child model calls |
| `Runesvaner.Sample.SemanticKernel` | Semantic Kernel adapter with SK/MEAI de-duplication |
| `Runesvaner.Sample.VectorData` | Vector search recording: collection, top_k, duration |
| `Runesvaner.Sample.OpenAIProtocol` | OpenAI protocol path against a local mock, with HTTP segments |
| `Runesvaner.Sample.Aot` | Native AOT smoke: non-streaming, streaming, and error path |
| `Runesvaner.Sample.RealProvider` | One env-driven request to a real OpenAI-compatible endpoint |

</details>

### Wire it into your app

```csharp
builder.Services.AddRunesvaner(options =>
{
    options.ApplicationName = "support-api";
    options.Provider = "openai";
    options.StorageMode = StorageMode.Sqlite;   // default for libraries and apps
    options.StoragePath = ".runesvaner";
});

var client = new ChatClientBuilder(innerChatClient)
    .UseRunesvaner()
    .Build(serviceProvider);
```

<details>
<summary><b>Manual wiring (no dependency injection)</b></summary>

```csharp
var store = new JsonlRunesvanerStore(".runesvaner");
var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
{
    ApplicationName = "support-api",
    StorageMode = StorageMode.Jsonl
});

var client = new RunesvanerChatClient(innerChatClient, recorder);
```

`StorageMode` and `StoragePath` are consumed by `AddRunesvaner`. When you construct a recorder manually, pass the store explicitly — the recorder does not create one.

</details>

<details>
<summary><b>Storage, streaming, retention, and Native AOT notes</b></summary>

- **Storage modes** — `Sqlite` is the default for libraries and apps; `Jsonl` is the default for the AOT CLI and samples to reduce native dependencies; `Memory` is available for tests and short-lived processes. Automatic fallback from SQLite to JSONL on initialization failure is not implemented yet: choose `StorageMode.Jsonl` in AOT or environments without a native SQLite library.
- **Streaming** — the Microsoft.Extensions.AI decorator records chunk count, TTFT, ITL P50/P95, tokens/s, finish reason, and interruption flags while preserving cancellation semantics.
- **Retention** — age and size thresholds are enforced by the JSONL and SQLite stores.
- **Native AOT** — publish the AOT sample with the command below. Local Windows publishing requires the Visual Studio Desktop development with C++ workload (linker); CI covers AOT smoke on Windows and Linux.

```bash
dotnet publish samples/Runesvaner.Sample.Aot -c Release -r win-x64 --self-contained true
```

</details>

### CLI

Run from source with `dotnet run --project src/Runesvaner.Cli -c Release -- <command>`.

| Command | Purpose |
| --- | --- |
| `report` | Print a summary of captured requests (default); `--tree` nests child requests under their parent. |
| `doctor` | Check the data directory, capture backend, and record count. |
| `costs` | Aggregate captured cost by provider and model. |
| `pricing validate --builtin` / `--path <file>` | Validate a price table. |
| `reconcile --billing <csv>` | Compare recorded cost against a provider billing CSV (default 5% threshold). |
| `run -- <command>` | Run a command with `RUNESVANER_DATA_PATH` configured. |
| `export --format json\|jsonl --output <file>` | Export captured requests. |
| `open` | Start the local Studio. |

`--path <directory>` selects the data directory (default `.runesvaner`).

### Studio

<p align="center">
  <img src="https://karlmoriaty.github.io/runesvaner/assets/studio-cost-ledger.png" alt="Runesvaner Studio: cost summary, sessions, and cost by provider and model" width="860" />
</p>

<p align="center"><sub>Runesvaner Studio — local, read-only, loopback and token protected.</sub></p>

```bash
npm ci --prefix src/Runesvaner.Studio.UI
npm run build --prefix src/Runesvaner.Studio.UI
dotnet run --project src/Runesvaner.Studio -c Release
```

Studio binds to `127.0.0.1` on a random port and prints a one-time URL containing a local token. It is read-only, loopback-only, and never serves prompt or completion content. It includes a cost ledger, latency waterfall, agent child tree, request detail, session browser, compare view, status/model/time filters, and JSON export. See the [Studio README](src/Runesvaner.Studio/README.md).

## Packages

<!-- packages:start -->
10 packable libraries, all targeting `net10.0`. The CLI and Studio are applications in this repository, not packages.
<!-- packages:end -->

| Package | Role |
| --- | --- |
| `Runesvaner.Abstractions` | Core models, enums, and interfaces |
| `Runesvaner` | Recorder, options, cost engine, price-table loader, budgets, sampling, storage contracts |
| `Runesvaner.MicrosoftExtensionsAI` | Chat and embedding decorators for Microsoft.Extensions.AI |
| `Runesvaner.SemanticKernel` | Semantic Kernel chat recording with SK/MEAI de-duplication |
| `Runesvaner.VectorData` | `IVectorSearchable` search recording: collection, top_k, duration |
| `Runesvaner.Http` | HTTP segments: Queue, Connect, Upload, ProviderQueue, Generation; optional TLS probe |
| `Runesvaner.Storage.Jsonl` | JSONL store — CLI and AOT default |
| `Runesvaner.Storage.Sqlite` | SQLite store — library default, WAL, query pushdown, retention |
| `Runesvaner.Exporters.OpenTelemetry` | Optional OTLP exporter for spans and metrics, aligned with GenAI semantic conventions |
| `Runesvaner.Extensions.DependencyInjection` | `AddRunesvaner()` and `UseRunesvaner()` |

<sub>The optional OpenTelemetry exporter pulls in the OpenTelemetry SDK; validate it separately before using it inside a Native AOT application.</sub>

## Architecture

```mermaid
flowchart LR
    App[.NET AI app] --> MEAI[Microsoft.Extensions.AI adapter]
    App --> SK[Semantic Kernel adapter]
    App --> VD[VectorData adapter]
    App --> HTTP[HTTP segments]
    MEAI --> Core
    SK --> Core
    VD --> Core
    HTTP --> Core
    Core["Runesvaner core<br/>recorder · segmenter · cost engine · sampling · budgets"] --> Ring[Ring buffer]
    Ring --> Writer[Bounded background writer]
    Writer --> Store[(SQLite / JSONL)]
    Store --> CLI[CLI]
    Store --> Studio[Studio]
    Core -. optional .-> OTLP[OTLP exporter]
    Core --> Signals["ActivitySource · System.Diagnostics.Metrics"]
```

**Design principles**

1. **Business requests first** — a collector failure must never fail a business request.
2. **Zero-dependency core** — `Runesvaner.Abstractions` and `Runesvaner` do not depend on the OpenTelemetry SDK.
3. **AOT first-class** — no reflection, `Assembly.Load`, or `Reflection.Emit` in core paths.
4. **No content by default** — content capture is explicit, opt-in, and local by default.
5. **Explainable estimates** — unmeasurable intervals are marked `estimated`, not presented as exact.

## Performance

| Metric | Result |
| --- | --- |
| Recorder overhead — mean | **324.9 ns** per request |
| Recorder overhead — P95 | **3.70 µs** per request |
| Allocation per recorded request | **~1.3 KB** |
| CI regression gate | P95 ≤ 500 µs and ≤ 2 KB per request |
| Studio first screen — 10,000 JSONL records | **~0.84 s** cold (serial sum), within the 1 s target |

<sub>Recorder-only microbenchmark from 2026-11-26 (.NET 10, i7-13650HX, in-memory no-op store). It excludes provider network time, serialization, and disk I/O. Full methodology and caveats: [docs/benchmarks-baseline.md](docs/benchmarks-baseline.md).</sub>

## Documentation

Readable online at **[karlmoriaty.github.io/runesvaner](https://karlmoriaty.github.io/runesvaner/)**. English is the source of truth; the Chinese legacy translation lives in [`docs/zh-Hans/`](docs/zh-Hans/README.md).

| Collection | Documents |
| --- | --- |
| **Design** | [Project charter](docs/00-project-charter.md) · [Market research](docs/01-market-research.md) · [Problem and personas](docs/02-problem-and-personas.md) · [PRD](docs/03-prd.md) · [UI/UX design](docs/04-ux-and-visual-design.md) · [Technical design](docs/05-technical-design.md) · [Observability model](docs/06-observability-model.md) · [Public API design](docs/07-api-design.md) · [Native AOT strategy](docs/08-native-aot-strategy.md) · [Security and privacy](docs/09-security-privacy.md) |
| **Examples** | [Console](docs/20-example-console.md) · [RAG pipeline](docs/21-example-rag-pipeline.md) · [Streaming](docs/22-example-streaming.md) · [OpenAI protocol](docs/23-example-openai-protocol.md) · [Semantic Kernel + VectorData](docs/24-example-ecosystem.md) |
| **Reference** | [Compatibility matrix](docs/25-compatibility-matrix.md) · [Benchmark baseline](docs/benchmarks-baseline.md) · [Pricing data](pricing/README.md) · [Reconcile example](examples/reconcile/README.md) · [OTLP exporter](src/Runesvaner.Exporters.OpenTelemetry/README.md) · [Studio](src/Runesvaner.Studio/README.md) |
| **Project** | [Roadmap](docs/11-roadmap.md) · [Testing and benchmarks](docs/12-testing-and-benchmarks.md) · [Risk register](docs/13-risk-register.md) · [Decision log](docs/15-decision-log.md) · [Brand naming](docs/16-brand-naming.md) · [Open-source governance](docs/10-open-source-governance.md) · [Maintainers wanted](docs/28-maintainers-wanted.md) · [Full document index](docs/README.md) |

## Status and roadmap

Current release: **`0.3.0-alpha.2`** (10 packages attached to the GitHub Release, not yet published to NuGet). CI runs on Windows and Linux: build, tests, RAG capture and report, price-table validation, performance gate, API baseline, package verification, Studio UI build, docs site build, and Native AOT smoke.

| Milestone | Theme | Status |
| --- | --- | --- |
| M0 | Design freeze | **Complete** — D-01–D-25 decided, governance in place |
| M1 | Walking skeleton | **Complete** — recorder, Microsoft.Extensions.AI decorator, JSONL and SQLite stores, CLI, benchmark baseline, AOT smoke |
| M2 | MVP | **Complete** — cost engine, streaming statistics, OTLP exporter, Studio, DI integration, retention, content capture and privacy controls |
| M3 | Beta | **Code and docs complete** — Semantic Kernel, VectorData, tail sampling, budgets, docs site with search, five end-to-end examples, compatibility matrix, published articles. Open: NuGet preview (deferred by owner), external contributors |
| M4 | 1.0 | **Planned** — stable public API, performance and security audit, maintainer pipeline |

<details>
<summary><b>Implemented scope in detail</b></summary>

- **Adapters** — Microsoft.Extensions.AI chat (streaming and non-streaming) and embedding decorators; Semantic Kernel chat decorator with bidirectional SK/MEAI de-duplication; VectorData search decorator (collection, top_k, duration); `Runesvaner.Http` segments (Queue, Connect, Upload, ProviderQueue, Generation) plus an optional TLS probe (estimated/derived, off by default).
- **Cost** — cost engine with cached, reasoning, batch, and unknown handling; versioned JSON price-table loader; built-in verified snapshot (6 entries, checksum-asserted) with user overrides; billing CSV reconciliation; retry duplicate-billing evidence (`attempt`, `retry_wait`, `billing.status`, provider request ID); partial cost aggregation.
- **Streaming and usage** — TTFT, ITL P50/P95, tokens/s, chunk count, interruption, cancellation, and partial responses; opt-in token estimation with an `estimated`/`mixed` usage source.
- **Storage and reliability** — JSONL and SQLite stores with keyset cursor, filter pushdown, WAL, and indexed migration; retention policies; bounded background writer with oldest-drop, failure threshold, and self-monitoring counters.
- **Privacy** — content capture modes (`None` by default, `Metadata`, `Full`); capture-time secret redaction via `IRunesvanerContentRedactor`; keyed content hashes; bounded capture length with visible truncation; sensitive-header denylist; owner-only permissions on Unix (0600) and Windows (NTFS DACL, inheritance disabled); Studio origin and header hardening.
- **Sampling, budgets, and attribution** — head sampling; tail sampling keeps errors, slow, and over-budget requests with weighted cost aggregation; request/session/feature budget thresholds and alerts; attribution by provider, normalized endpoint, feature, prompt version, application, and environment, plus salted hashed tenant/user identifiers; W3C `trace_id` with `traceparent` propagation.
- **OpenTelemetry** — optional OTLP exporter aligned with GenAI semantic-convention attribute names (cached input, reasoning output, finish reasons, `error.type`, `server.address`), documented histogram boundaries, metric labels free of per-call identifiers, and collector self-observation instruments (queue length, drops by reason, write duration per store).
- **Verification** — xUnit v3 suite; Windows and Linux CI; TTFT accuracy verified within 10 ms on a local mock; OTLP/HTTP collector end-to-end; every package ships its README and XML documentation.

</details>

Next up: NuGet preview publication (deferred by the owner), opening external contribution under the effective CLA, and the M4 1.0 track.

### Published articles

- **dev.to** — [Why your .NET AI request is slow: a segment-by-segment teardown](https://dev.to/karlmoriaty/why-your-net-ai-request-is-slow-a-segment-by-segment-teardown-5f4o)
- **Reddit r/dotnet** — [Discussion thread](https://www.reddit.com/r/dotnet/s/pYVZnHmCzu)
- **知乎** — [专栏文章](https://zhuanlan.zhihu.com/p/2110099755946844614)
- Drafts live in `docs/articles/`.

## Contributing

This is a personal open-source project, not affiliated with any organization. It uses **Apache-2.0 + ICLA/CCLA** (D-03/D-04). The CLA has been effective since 2026-11-28; external pull requests are welcome after signing it in the PR. Co-maintainers and reviewers are wanted — see [Maintainers wanted](docs/28-maintainers-wanted.md), [CONTRIBUTING.md](CONTRIBUTING.md), and [CLA.md](CLA.md).

## License

Apache License 2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).

---

<p align="center">
  <sub>Copyright © 2026 <a href="https://github.com/karlmoriaty">karlmoriaty</a> · Licensed under the Apache License 2.0.</sub>
</p>
