# Security and Privacy Design

| Field | Value |
| --- | --- |
| Document status | Draft |
| Version | 0.1 |
| Date | 2026-11-25 |
| Audience | Engineering, Security, Compliance |
| Related documents | `05-technical-design.md`, `06-observability-model.md`, `10-open-source-governance.md` |

---

## 1. Security Goals

1. **Do not leak content**: Do not collect Prompt / Completion by default; do not record secrets.
2. **Do not expand the attack surface**: Local Studio binds to loopback only, requires a token, and uses no external resources.
3. **Do not break the business**: A failure in the collection pipeline does not affect requests.
4. **Auditable**: Users can check where data is, how long it is retained, and where it is exported.
5. **Trustworthy supply chain**: Minimal dependencies, signing, SBOM, vulnerability response.

---

## 2. Assets and Trust Boundaries

### 2.1 Assets

| Asset | Sensitivity | Location |
| --- | --- | --- |
| Prompt / Completion | High | Process memory, optional local files |
| API Key / Token | Very high | Process memory, environment variables |
| Tenant / user identifiers | High | Local files, export |
| Cost and usage | Medium | Local files, export |
| Price table | Low | Local files, in-package |
| Local Studio token | High | Process memory, temporary files |
| Diagnostic session files | Medium-high | User directory |

### 2.2 Trust boundaries

    [Business process]
      ├── Runesvaner collection (same process, trusted)
      ├── Local file system (user permissions, semi-trusted)
      ├── Studio HTTP (loopback, authentication required)
      └── OTLP export (external network, untrusted)

| Boundary | Threat |
| --- | --- |
| In-process | Malicious libraries, reflection abuse, memory dumps |
| File system | Access by other local users, symbolic links, path traversal |
| Studio HTTP | DNS rebinding, CSRF, XSS, unauthorized access |
| OTLP | Man-in-the-middle, wrong endpoint, sensitive field leakage |
| Price table | Malicious JSON, path traversal, remote tampering |
| Supply chain | Dependency poisoning, build machine compromise |

---

## 3. Privacy Design

### 3.1 Content capture levels

| Level | Collected | Default | Purpose |
| --- | --- | --- | --- |
| `None` | Prompt/Completion not collected | Yes | The vast majority of scenarios |
| `MetadataOnly` | Length, hash, token estimate | No | Correlation needed without viewing content |
| `Full` | Original text (with limits) | No | Local debugging, explicitly enabled |

Rules:

- When `Full` is enabled, the CLI and Studio display a prominent warning.
- `Full` is retained for 7 days by default and is not included in regular aggregate exports.
- `Full` does not change the default OTLP export behavior; redaction is mandatory before export.

**Batch capture (embeddings).** An embedding call sends a batch, and it is captured as **one** prompt field holding
the texts joined in the caller's order - the same string the local token estimate is measured from, so the length
reported in a detail panel is the basis of the cost rather than a second, unreconcilable number. There is no response
side: a returned vector is not text, and its dimensions are already a tag. Per-input capture is deliberately not done;
the record has one content slot, so splitting would either have to drop entries or invent a second schema for one
operation. `embedding.count` on the tag says how many documents the stored text stands for.

Capture stays behind the same three levels (`None` default), the same limits, and the same mandatory redaction: a
batch is usually the customer document set, which is the most sensitive thing this tool ever sees, and the failure
case worth reading is a rejected batch, so the capture is recorded before the call returns rather than after it
succeeds.

### 3.2 Hashing and identifiers

- `user` / `tenant` are truncated SHA-256 (16 hex) with a process-level salt by default.
- The salt is stored in a local configuration file with permissions 0600; it is not exported (implemented: `RunesvanerAttributionKeys.Tenant` and `UserId` are hashed into `TenantHash` / `UserHash` with `RunesvanerOptions.IdentificationSalt`, falling back to a random per-process salt so captures from two runs cannot be joined by tenant unless the salt is set explicitly; the raw values are dropped from the recorded tags. The 0600 salt file itself is still open, see the issue queue.)
- `Metadata` capture hashes prompt and completion text with HMAC-SHA-256 keyed by the same identification salt, truncated to 16 hex. Plain SHA-256 was not acceptable here: a short prompt hashed unsalted can be recovered by dictionary attack, which would leak the prompt through the very mode whose purpose is not to store it. A capture file therefore identifies repeated content only to whoever holds the salt.
- Hashing is not a promise of anonymization; the document clearly states the boundary of "correlatable, irreversible".
- Low-sensitivity dimensions such as `model`, `provider`, and `feature` are not hashed.

### 3.3 Sensitive Headers

Dropped by default:

- `Authorization`
- `Proxy-Authorization`
- `api-key`
- `x-api-key`
- `cookie`
- `set-cookie`
- `x-amz-security-token`
- `x-goog-api-key`

Rules (implemented: `RunesvanerHeaderPolicy`, `RunesvanerHttpHandler`):

- Only explicitly allowlisted headers are collected. `RunesvanerOptions.CollectRequestHeaders` and
  `CollectResponseHeaders` are empty by default, so a default configuration stores no header tags at all.
- The denylist above is absolute, not a default that an allowlist can override. "Allowlist takes precedence"
  means a header must survive both gates: unlisted names are never collected, and denylisted names are never
  collected *even when listed*. A policy built by hand cannot store a cookie either, so the guarantee does not
  depend on the caller going through the DI registration.
- Naming a denylisted header in an allowlist is a configuration error and fails at startup from `AddRunesvaner`,
  with the offending names in the message. Silently dropping it would leave an operator diagnosing a column they
  believe they filled.
- Stored as tags `header.request.<name>` and `header.response.<name>`, lowercased. The direction is part of the
  name because one header can legitimately be allowlisted on both sides, and a single namespace would let
  whichever was written last silently replace the other. Tags never become metric labels, so a custom header
  cannot multiply label cardinality.
- Values pass through `IRunesvanerContentRedactor` before storage, are cut at `MaxHeaderValueLength` with a
  visible truncation marker, are rejected outright when they contain a control character, and at most
  `MaxCapturedHeaders` are stored per request.
- Request bodies and raw URLs remain out of scope here: they are covered by content capture and endpoint
  normalization respectively, and a header allowlist is not a way to reach them.

### 3.4 Logs

- Logs do not contain Prompt, Completion, Key, or Cookie (implemented: content captured under `Full` is passed through `IRunesvanerContentRedactor` before it is stored - by default `RunesvanerSecretRedactor`, which replaces `api-key`/`Authorization` assignments, provider key prefixes, AWS access-key ids, cookies, PEM private keys, and JWTs - and the stored length is bounded by `RunesvanerOptions.MaxCapturedCharacters`, with `promptTruncated` / `responseTruncated` recorded so a cut is visible rather than silent. The redactor that produced a capture is named on the record as `content.redactorVersion`. Setting `RunesvanerOptions.ContentRedactor` to null while capturing `Full` is rejected by `AddRunesvaner`, and the decorator default is the built-in secret redactor, so storing raw user text takes a deliberate choice.)
- Error messages record only hashes or types; sensitive content in the original exception message (which may contain the request body) is not recorded.
- Debug logging is off by default; a warning is displayed when enabled.

### 3.5 Retention and Data Minimisation

Retention is a privacy control, not just a disk-space one: a capture holds prompts, identifiers, and cost data,
and an unbounded store quietly accumulates it. `RetentionDays` and `MaxStorageBytes` (§9.4 of the technical design)
therefore apply in every storage mode, including Memory mode and the in-memory store used by tests and samples -
both of which used to accept the settings and ignore them.

A capture is never emptied by its size budget even when the configured number is smaller than one record, and the
file holding the most recently written record is protected alongside the active session file. An operator who wants
data gone on request uses the delete path (`runesvaner clean`, or `PruneAsync` with a retention window) rather than
a size threshold, and should read a budget as an upper bound on **stored content**: pages, indexes, and the SQLite
file's high-water mark make the on-disk size larger than the number configured, so quoting disk usage from
`MaxStorageBytes` overstates the control's effect.

---

## 4. Local Studio Security

### 4.1 Network binding

- Defaults to `127.0.0.1` with a random port.
- Default `0.0.0.0` is prohibited; if the user explicitly requests remote access, you must:
  - Display a high-risk warning.
  - Require an access token to be set.
  - Document the responsibilities for reverse proxy and TLS.

### 4.2 Authentication

- Generate a 32-byte random token at startup (`RandomNumberGenerator`).
- The URL carries a one-time token; the API uses `Authorization: Bearer`.
- The token is stored only in process memory; it becomes invalid when the process exits.
- Do not write the token to shell history: CLI output uses the `open` command or a local file.

### 4.3 Host validation and DNS rebinding

- Validate that the `Host` header is `127.0.0.1:<port>` or `localhost:<port>`.
- Validate that `Origin` (if present) is same-origin.
- Disable CORS; do not respond to cross-origin preflight requests.
- Set `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`.
- CSP: `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'`.
- Do not use external CDNs, fonts, or icons.

### 4.4 Input handling

- Query parameter allowlist and length limits.
- Pagination limits (default 100, maximum 1000).
- Sort field allowlist to prevent SQL injection.
- JSONL parsing uses `Utf8JsonReader` + source generation; unknown fields are ignored.
- Rendering uses React default escaping; `dangerouslySetInnerHTML` is prohibited.
- File name/path parameters do not accept user input; session IDs are validated as ULIDs.

### 4.5 CSRF

- The local token already provides authentication; additionally require:
  - All write operations use `POST` + `Content-Type: application/json`.
  - Validate `Origin` / `Sec-Fetch-Site`.
  - Do not use cookie authentication.

---

## 5. File System Security

| Threat | Mitigation |
| --- | --- |
| Path traversal | All paths consist of a configured root directory + fixed subdirectories; reject `..` (implemented: `RunesvanerDataPath.Validate` rejects `..` on the configured text before `GetFullPath` can collapse it, and the subdirectory names are fixed by the stores) |
| Symbolic links | Check that the target is not a symlink before writing; open safely using `FileOptions` (implemented: a configured root that *is* a link is refused outright, because both the writes and the permission change below would land wherever the link points) |
| Excessive permissions | Unix `0600` files, `0700` directories; Windows ACL for the current user only (implemented: `RunesvanerFileSecurity` sets Unix modes and, on Windows, replaces the descriptor with a single current-user allow ACE and disables inheritance; restricting the directory is what carries the protection to `SQLITE -wal`/`-shm` created later. Filesystems without ACL support - FAT, exFAT media, shares that do not map ACLs - cannot honour this promise, and `RunesvanerFileSecurity.LastRestrictionError` reports the failure instead of staying silent) |
| File replaced | Validate the inode/handle when opening; use exclusive writes for sensitive files |
| Disk exhaustion | Retention policy + maximum size + circuit breaker |
| Malicious JSONL | Limit line size, nesting depth, and field count (implemented: `RunesvanerJsonLimits` is the single source for all three bounds and names the one a record broke; applied on the JSONL and SQLite read paths, with rejections counted for `runesvaner doctor` and Studio's health endpoint) |
| SQLite WAL/SHM | Same permissions as the main database (0600); cleaned up on shutdown; do not accept user-specified paths |
| Archive bomb | Compressed import is not supported; if supported, limit the decompression ratio |

### 5.0 Configured roots

A capture root is not merely somewhere to read: opening one creates its `sessions/` layout or its database and
sidecars, and tightens the directory's permissions so the files created later inherit the protection. On Windows
that tightening *replaces* the directory's DACL with an owner-only one. So a root that arrives from configuration
nobody typed - a cloned repository's `appsettings.json`, a `RUNESVANER_DATA_PATH` inherited from a CI image, a
`--path` completed from history - has to be judged before any of that happens, not merely normalized.

`RunesvanerDataPath.Validate` accepts a root when one of these is true, and refuses it otherwise:

| Case | Verdict | Why |
| --- | --- | --- |
| Path does not exist yet | accepted | Nothing is there to damage; the store creates and owns it |
| Existing but empty | accepted | same |
| Already a capture (`sessions/`, `runesvaner.db`, or a `.jsonl` carrying a `runesvaner.event.` envelope) | accepted | re-opening one's own data must not be blocked by the guard |
| Named for the purpose (`.runesvaner`, `*runesvaner*`, `*capture*`) | accepted | the operator chose this directory for the tool, even if it holds files the tool did not write |
| Filesystem root, the user's home, a device or UNC namespace, a symlink | refused | these are the places a mis-set variable points, and they are the ones whose permissions cannot be restored from the tool that broke them |
| Existing, non-empty, and not a capture | refused | tightening it would change access to somebody's unrelated data |

The refusal is surfaced by each entry point that takes a configured root - the stores' constructors,
`Studio:DataPath` at startup, and every CLI command with `--path` - and the CLI exits 2 rather than falling back to
the default, because a report that silently reads a different directory looks exactly like a report of nothing.

An unreadable existing directory is treated as non-empty: the conservative answer to "should I change permissions
here" is no.

### 5.1 Read-path bounds

A capture is an artifact that leaves the machine: it gets zipped into a bug report, pasted into an issue, and
opened in Studio on someone's laptop. So the reader treats its own input as hostile, with three bounds published
as one type rather than repeated as magic numbers in two storage implementations:

| Bound | Constant | Why it is where it is |
| --- | --- | --- |
| Line size | `RunesvanerJsonLimits.MaxLineLength` | A record is a few kilobytes because captured text is bounded by the content policy; the bound has to be far above that to be believable, and far below "gigabyte" to be a defence. Checked while reading, before a line is assembled, so an over-long line costs a buffer rather than the memory it would have needed to hold it. |
| Nesting depth | `MaxDepth` | Checked by a forward token walk, so a deeply nested document is refused before anything recurses into it. |
| Properties per object | `MaxPropertiesPerObject` | Counted per object rather than per document, because a legitimate record holds many small objects: segments, usage, tags. |

A record that breaks a bound is skipped, not fatal: one hostile line must not make a directory unreadable, which
is also what a half-written line from a crashed process already needed. Skipping silently is the other failure
mode - the totals then look complete - so each rejection names the bound, the source, and its position:

    Parse audit: 3 skipped: 1 over the line-length bound, 1 nested too deeply, 1 not parseable
      skipped /home/dev/.runesvaner/sessions/20261128.jsonl:4 (LineLength, 1048577 characters)

`IRunesvanerReadObserver` is the seam; `RunesvanerReadAudit` is the counting implementation Studio and the CLI
attach to a store when they open a capture.

Default directories:

    ~/.runesvaner/            # User-level
    .runesvaner/              # Project-level (preferred)

v1 platform scope: Windows 10/11 and Linux; macOS is a non-goal (D-15).

---

## 6. Export Security

### 6.1 OTLP

- Off by default.
- The endpoint must be explicitly configured; `http://` is not allowed by default (except localhost).
- Supports `https://` and local collectors.
- Headers are stored in the configuration with permissions 0600; redacted in logs.
- Execute `IContentRedactor` before export.
- Failures do not affect the business.

### 6.2 Exported fields

Exported by default:

- Time, duration, segments, tokens, cost, provider, model, status.
- Parsed rate-limit readings (`RateLimit`: tier names, limits, remaining counts, reset intervals, `Retry-After`).
  These are the provider's own quota arithmetic about the caller's plan, not user content, so they are on by
  default - while the header strings they were derived from stay behind the §3.3 allowlist.
- `feature`, `tenant_hash`, `prompt_version` (low cardinality, hashed).

Not exported by default:

- Prompt / Completion original text.
- `user_id` original text.
- Raw URL (may contain query parameters). (`RunesvanerAttribution.NormalizeEndpoint` stores scheme + host + path only, so an
  `?api-key=` or an encoded prompt in the query never reaches storage.) When token estimation is enabled
  the prompt and completion text are read to count characters and are not retained; storage keeps counts
  and the `tokens.estimator` version.
- Raw exception messages.
- Raw HTTP headers, including the quota headers above: the stored form is the parsed reading, not the original
  value (`RunesvanerHeaderPolicy`, §3.3).

### 6.3 Third-party compatibility

- Langfuse / Phoenix receive via OTLP; field mappings are listed in the documentation.
- The privacy policies of third-party platforms are not guaranteed; users must evaluate them themselves.
- Provides a "local-only" mode with no export at all.

---

## 7. Supply Chain Security

| Measure | Description |
| --- | --- |
| Dependency minimization | Core has zero third-party dependencies; optional packages are on demand |
| Version pinning | Centrally managed in `Directory.Packages.props` |
| NuGet signing | Release packages are signed; dependency signatures are verified |
| SBOM | SPDX/CycloneDX generated on every release |
| CodeQL | GitHub Actions weekly + on PR |
| Dependabot | Weekly dependency updates; immediate security updates |
| Secret scanning | Enable GitHub secret scanning + push protection |
| Build isolation | GitHub-hosted runners; least-privilege tokens |
| Release authentication | NuGet Trusted Publishing (OIDC), no long-lived API keys |
| Artifact signing | GitHub Artifact Attestations (if available) |
| Code review | At least 1 maintainer approval; 2 people for sensitive changes |

### 7.1 Dependency review checklist

New dependencies must answer:

1. Is the license compatible with Apache-2.0?
2. Does it support AOT/Trim?
3. Maintenance status and security record?
4. Size increase?
5. Can it be replaced?
6. Does it introduce native dependencies?

---

## 8. Threat Model (simplified STRIDE)

| Threat | Scenario | Mitigation |
| --- | --- | --- |
| Spoofing | Forged Studio requests | Local token + Host/Origin validation |
| Tampering | Tampered JSONL / price table | Checksums; open read-only (implemented: the SQLite read path opens with `Mode=ReadOnly` and never migrates - see `SqliteRunesvanerStore.OpenForReading`, and `IRunesvanerOpenInfo` reports which kind of open actually happened); version field |
| Repudiation | Cannot prove data provenance | session_id, timestamp, schema version |
| Information Disclosure | Prompt leakage | Not collected by default; export redaction; file permissions |
| Denial of Service | Many requests cause queue growth | Backpressure, drop oldest, circuit breaker |
| Elevation of Privilege | Write files via path traversal | Path allowlist, symlink check |
| XSS | Malicious Prompt rendered in Studio | React escaping; CSP; no HTML injection |
| CSRF | Malicious web page calls local API | token + Origin validation |
| DNS Rebinding | Malicious domain resolves to 127.0.0.1 | Host validation + token |
| Supply chain | Malicious NuGet package | Signing, pinning, review, SBOM |
| Prompt injection | Malicious content affects diagnostic conclusions | Diagnostic conclusions are based only on numeric values; content is not executed |

> Prompt injection is not an execution risk for Runesvaner (it does not call an LLM to process content), but if "AI-assisted root cause analysis" is added in the future, it must be re-evaluated.

---

## 9. Compliance Notes

The following are engineering recommendations, not legal advice:

- **GDPR**: If user identifiers or content are collected, the legal basis, retention period, and data subject rights must be defined.
- **CCPA**: Provide deletion and export mechanisms.
- **Data residency**: Local-first naturally satisfies this; OTLP export requires the user to confirm the region.
- **Industry compliance**: In healthcare and financial scenarios, `ContentCapture.None` is the default.
- **DPA**: The project itself does not provide SaaS and has no DPA; enterprises self-hosting must evaluate it themselves.

---

## 10. Security Testing

| Test | Frequency |
| --- | --- |
| Dependency vulnerability scanning | Every PR + daily |
| CodeQL | Every PR + weekly |
| Secret scanning | Every push |
| Path traversal/symlink tests | Every storage change |
| Studio authentication bypass tests | Every API change |
| XSS/CSRF tests | Every UI change |
| Malicious JSONL fuzzing | From M2 |
| AOT security smoke | Every release |
| Third-party penetration testing | Before 1.0 (budget permitting) |

---

## 11. Vulnerability Response

1. Receive: `SECURITY.md` provides a private channel.
2. Acknowledge: respond within 48 hours.
3. Fix: P0 within one release cycle; P1 within two cycles.
4. Disclose: 90 days after the fix or as agreed with the reporter.
5. Credit: listed after consent.
6. CVE: request when necessary.

---

## 12. Incident Response Plan

| Incident | Action |
| --- | --- |
| Package poisoned | Delist the package, publish a security advisory, rotate keys |
| Studio authentication bypass | Release a patch immediately, advise users to shut down Studio |
| Content leakage | Stop export, clean up files, notify users |
| Supply chain attack | Freeze releases, audit the build, rebuild artifacts |
| Price table error | Release a corrected version, annotate historical data |

---

## 13. Decision Status

D-01–D-25 have all been decided; see `15-decision-log.md`. Directly related to this document:

- D-07: Library SQLite by default; CLI AOT JSONL by default; fallback on failure.
- D-09: Default content capture is `None`.
- D-10: No commercialization for now; unbundled sponsorship is accepted; no hosted service.
- D-11: Trademark held personally; successor transfer possible after 36 months of inactivity.
- D-13: OTLP off by default.
- D-20: No forced compatibility with third-party semantics.