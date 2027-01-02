using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Runesvaner;

/// <summary>Creates request scopes, applies sampling, tracks budgets, and persists records.</summary>
public sealed class RunesvanerRecorder : IRunesvanerRecorder
{
    /// <summary>
    /// Fallback salt for the lifetime of a process, used when RunesvanerOptions.IdentificationSalt is unset.
    /// Random on purpose: without a configured salt, captures from two runs must not be joinable by tenant,
    /// which is the safe direction to fail in. docs/09-security-privacy.md §3.2 asks for a 0600 file holding
    /// the salt; until that exists, correlation across restarts requires an explicit option.
    /// </summary>
    internal static string ProcessIdentificationSalt { get; } =
        Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private readonly IRunesvanerStore _store;
    private readonly RunesvanerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly RunesvanerBudgetTracker? _budget;
    private readonly RunesvanerSelfMonitor _monitor;
    private readonly string _sessionId;

    /// <summary>Creates a recorder over the supplied store, options, clock, budget tracker, and counters.</summary>
    /// <param name="store">Destination for completed records.</param>
    /// <param name="options">Collection configuration.</param>
    /// <param name="timeProvider">Clock used for timestamps, overridable in tests.</param>
    /// <param name="budget">Budget tracker, created from the options when omitted.</param>
    /// <param name="monitor">
    /// Counters for persistence failures. Without one a failed write stays invisible, and the pipeline is
    /// specified to never break the business request, so counting is the only remaining signal.
    /// </param>
    public RunesvanerRecorder(
        IRunesvanerStore store,
        RunesvanerOptions? options = null,
        TimeProvider? timeProvider = null,
        RunesvanerBudgetTracker? budget = null,
        RunesvanerSelfMonitor? monitor = null)
    {
        _store = store;
        _options = options ?? new RunesvanerOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        // The thresholds and the alert callback live on the options, so a recorder built from them has
        // to own a tracker; taking one by hand still wins.
        _budget = budget ?? (_options.Budget.NeedsTracking() ? new RunesvanerBudgetTracker(_options.Budget) : null);

        // The pipeline swallows persistence failures on purpose, so counting is the only way an operator
        // learns records are being lost; a recorder without counters would hide that.
        _monitor = monitor ?? new RunesvanerSelfMonitor();
        _sessionId = _options.SessionId ?? Guid.NewGuid().ToString("N");

        if (_options.SamplingRate is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.SamplingRate,
                "SamplingRate must be between 0 and 1.");
        }

        if (_options.TailSampling.SampleRate is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.TailSampling.SampleRate,
                "TailSampling.SampleRate must be between 0 and 1.");
        }

        if (_options.TailSampling.SlowThresholdUs < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.TailSampling.SlowThresholdUs,
                "TailSampling.SlowThresholdUs must not be negative.");
        }
    }

    /// <summary>Gets the session identifier used by this recorder.</summary>
    public string SessionId => _sessionId;

    /// <summary>Gets the persistence counters this recorder reports write failures to.</summary>
    public RunesvanerSelfMonitor Monitor => _monitor;

    /// <summary>Gets whether collection is enabled.</summary>
    public bool IsEnabled => _options.Enabled;

    /// <summary>Starts a request scope, or a no-op scope when disabled or sampled out.</summary>
    public IRunesvanerRequest StartRequest(RunesvanerRequestInfo info)
    {
        if (!_options.Enabled ||
            (_options.SamplingRate < 1 && Random.Shared.NextDouble() >= _options.SamplingRate))
        {
            return NoOpRequest.Instance;
        }

        return new RunesvanerRequestScope(
            RequestId(),
            _sessionId,
            WithDefaults(info),
            _store,
            _options,
            _timeProvider,
            _budget,
            _monitor);
    }

    /// <summary>Flushes pending records to the underlying store.</summary>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        => _store.FlushAsync(cancellationToken);

    /// <summary>
    /// Opens an agent-step trace. The step itself is recorded as a request whose segments are the durations of
    /// the children it contains, so a turn that spent its time in a tool is visible at the turn level too.
    /// </summary>
    /// <param name="info">The step's request information.</param>
    /// <returns>A trace to open children and tool steps in, or null when collection is disabled.</returns>
    public IRunesvanerOperationTrace? StartOperation(RunesvanerRequestInfo info)
    {
        var scope = StartRequest(info);
        if (scope is NoOpRequest)
        {
            // Sampling or a disabled recorder folded the step away; a trace over it would emit child records
            // with a parent that was never written.
            return null;
        }

        // The step publishes itself as the ambient parent, so calls made inside it inherit the link even where
        // no adapter wraps them - which is the difference from an inline scope.
        return RunesvanerOperationTrace.Open(this, scope);
    }

    private static string RequestId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Applies the application-wide attribution a caller is unlikely to repeat on every scope: the
    /// provider and endpoint default to the options, which is what lets a record price itself.
    /// </summary>
    private RunesvanerRequestInfo WithDefaults(RunesvanerRequestInfo info)
    {
        var provider = string.IsNullOrEmpty(info.Provider) ? _options.Provider : info.Provider;
        var endpoint = RunesvanerAttribution.NormalizeEndpoint(
            string.IsNullOrEmpty(info.Endpoint) ? _options.Endpoint : info.Endpoint);

        if (string.Equals(provider, info.Provider, StringComparison.Ordinal) &&
            string.Equals(endpoint, info.Endpoint, StringComparison.Ordinal))
        {
            return info;
        }

        // Tags are deliberately not copied here: integrations add dimensions after the call completes,
        // and the record reads them at that point.
        return info with { Provider = provider, Endpoint = endpoint };
    }

    private sealed class NoOpRequest : IRunesvanerRequest
    {
        public static NoOpRequest Instance { get; } = new();

        public string RequestId { get; } = Guid.NewGuid().ToString("N");

        public void RecordSegment(RunesvanerSegment segment)
        {
        }

        public void RecordUsage(RunesvanerUsage usage)
        {
        }

        public void RecordContent(RunesvanerContentCapture content)
        {
        }

        public void Complete(RunesvanerRequestResult result)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class RunesvanerRequestScope : IRunesvanerRequest, IRunesvanerEvidenceSink
    {
        private readonly RunesvanerRequestInfo _info;
        private readonly IRunesvanerStore _store;
        private readonly RunesvanerOptions _options;
        private readonly RunesvanerBudgetTracker? _budget;
        private readonly RunesvanerSelfMonitor _monitor;
        private readonly RunesvanerTraceContext _trace;
        private readonly string _sessionId;
        private readonly DateTimeOffset _startedAtUtc;
        private readonly long _startTimestamp;
        private readonly object _segmentGate = new();
        private readonly List<RunesvanerSegment> _segments = new(16);
        private RunesvanerUsage? _usage;
        private RunesvanerContentCapture? _content;
        private RunesvanerRateLimit? _rateLimit;
        private Dictionary<string, string>? _evidenceTags;
        private readonly List<(int Status, TimeSpan? RetryAfter, bool MayBeBilled)> _retries = [];
        private bool _completed;

        public RunesvanerRequestScope(
            string requestId,
            string sessionId,
            RunesvanerRequestInfo info,
            IRunesvanerStore store,
            RunesvanerOptions options,
            TimeProvider timeProvider,
            RunesvanerBudgetTracker? budget,
            RunesvanerSelfMonitor monitor)
        {
            RequestId = requestId;
            _sessionId = sessionId;
            _info = info;
            _store = store;
            _options = options;
            _budget = budget;
            _monitor = monitor;
            _trace = CaptureTrace();
            _startedAtUtc = timeProvider.GetUtcNow();
            _startTimestamp = Stopwatch.GetTimestamp();
        }

        public string RequestId { get; }

        public void RecordSegment(RunesvanerSegment segment)
        {
            lock (_segmentGate)
            {
                if (!_completed)
                {
                    _segments.Add(segment);
                }
            }
        }

        public void RecordUsage(RunesvanerUsage usage)
        {
            lock (_segmentGate)
            {
                if (!_completed)
                {
                    _usage = usage;
                }
            }
        }

        public void RecordContent(RunesvanerContentCapture content)
        {
            lock (_segmentGate)
            {
                if (!_completed)
                {
                    _content = content;
                }
            }
        }

        /// <inheritdoc />
        public void RecordRetry(
            int statusCode,
            TimeSpan? retryAfter,
            TimeSpan waited,
            long failedAtOffsetUs,
            bool mayBeBilled)
        {
            lock (_segmentGate)
            {
                if (_completed)
                {
                    return;
                }

                _retries.Add((statusCode, retryAfter, mayBeBilled));
                // The wait sits between the failed attempt and the retry, so the offset comes from the
                // failure and the length from what was actually waited.
                _segments.Add(new RunesvanerSegment(
                    SegmentKind.RetryWait,
                    Math.Max(0, failedAtOffsetUs),
                    Math.Max(0, waited.Ticks / 10),
                    false,
                    SegmentMeasurement.Derived));

                AddEvidenceTag("http.retriedStatus", statusCode.ToString(CultureInfo.InvariantCulture));

                // The delay the provider asked for is separate from the delay actually waited: the gap
                // between the two is client-side queueing, and rate-limit diagnosis needs both numbers.
                if (retryAfter is { } asked)
                {
                    AddEvidenceTag(
                        "http.retryAfter",
                        Math.Round(asked.TotalMilliseconds, 0, MidpointRounding.AwayFromZero)
                            .ToString(CultureInfo.InvariantCulture) + "ms");
                }

                // A rate limit rejection is known unbilled. Anything else has to be unknown, because a
                // provider can finish the generation and still fail the transport; unknown is what makes the
                // record worth flagging as possible double billing (docs/06-observability-model.md §7.3).
                AddEvidenceTag("billing.status", mayBeBilled ? "unknown" : "not_billed");
            }
        }

        /// <inheritdoc />
        public void RecordTag(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrEmpty(value))
            {
                return;
            }

            lock (_segmentGate)
            {
                if (!_completed)
                {
                    AddEvidenceTag(key, value);
                }
            }
        }

        /// <summary>
        /// Stores the quota evidence a response carried.
        /// </summary>
        /// <param name="rateLimit">Parsed rate-limit fields from that response.</param>
        /// <remarks>
        /// The last observation wins. After a retry the caller's standing is what the final response said, and
        /// keeping the rejected one would report an allowance the provider had already replaced.
        /// </remarks>
        public void RecordRateLimit(RunesvanerRateLimit rateLimit)
        {
            ArgumentNullException.ThrowIfNull(rateLimit);

            lock (_segmentGate)
            {
                if (!_completed)
                {
                    _rateLimit = rateLimit;
                }
            }
        }

        /// <summary>
        /// Returns the salted, truncated hash of a tenant or user identifier, or null when the call carried
        /// none. docs/09-security-privacy.md §3.2 requires this representation so a capture file cannot
        /// identify a customer on its own; the raw value stays in the caller's memory only.
        /// </summary>
        private string? IdentityHash(string tagKey)
        {
            if (_info.Tags is not { } tags
                || !tags.TryGetValue(tagKey, out var raw)
                || string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var salt = _options.IdentificationSalt ?? ProcessIdentificationSalt;
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(salt + "\n" + raw));

            // Sixteen hex characters, the width the privacy document specifies for identifiers.
            return Convert.ToHexStringLower(digest)[..16];
        }

        private void AddEvidenceTag(string key, string value)
        {
            _evidenceTags ??= new Dictionary<string, string>(StringComparer.Ordinal);
            _evidenceTags[key] = value;
        }

        public void Complete(RunesvanerRequestResult result)
        {
            RunesvanerUsage? usage;
            RunesvanerContentCapture? content;
            RunesvanerSegment[] segments;
            RunesvanerRateLimit? observed;

            lock (_segmentGate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                usage = _usage;
                content = _content;
                segments = _segments.ToArray();
                observed = _rateLimit;
            }

            // docs/06 §5.3 defines residual and overlap as computed values, and they are stored rather than
            // derived per reader so that Studio, the CLI, the OTLP exporter, and a JSONL export opened a month
            // later all describe the same call the same way - the same reason provider_queue and retry_wait are
            // written into the record instead of reconstructed at display time. A record with no segments is
            // left alone: "nothing was instrumented" is a different and honest statement from "all of it is
            // unexplained", and Studio renders the first case as such.
            if (segments.Length > 0)
            {
                var derived = RunesvanerSegmentDerivation.Derive(segments, result.DurationUs);

                if (derived.Count > 0)
                {
                    // Rebuilt only when something was added: copying the array to append nothing would put an
                    // allocation on every completed request for no information.
                    segments = [.. segments, .. derived];
                }
            }

            // A quota header describes the response it arrived with. When a retry produced a second response, the
            // later one is the state the caller is actually in, so the transport's observation replaces what the
            // scope itself reported rather than the other way round.
            var rateLimit = observed ?? result.RateLimit;

            var tags = CompleteTags(usage);

            // A caller may report the retry count it knows about; the transport layer proves at least as
            // much, so the recorded attempt count is the larger of the two and duplicate billing follows
            // only an attempt that may have been billed.
            var attempts = Math.Max(result.Attempt, _retries.Count + 1);
            var duplicateBilling = result.Attempt > 1 || _retries.Any(retry => retry.MayBeBilled);

            var cost = CalculateCost(result.ResponseModel, usage);
            var (keep, weight) = EvaluateTailSampling(result, cost);

            // An open agent step gets this request's duration mirrored onto it. This happens before the tail
            // decision on purpose: dropping the child's record does not make the time it took unreal, and a
            // step whose waterfall is missing that time would attribute it to nothing. The mirrored step uses
            // the ambient parent rather than the record's own parent field, because what matters here is where
            // in the call tree the work physically happened.
            RunesvanerRequestContext.MirrorToActiveParent(_info.Operation, _startTimestamp, result.DurationUs);

            if (!keep)
            {
                return;
            }

            var record = new RunesvanerRequestRecord(
                "runesvaner.request.v1",
                RequestId,
                _info.Operation.ToString(),
                _info.Provider,
                _info.RequestModel,
                result.ResponseModel,
                _startedAtUtc,
                result.DurationUs,
                result.TtftUs,
                result.Status.ToString(),
                usage,
                segments,
                tags,
                cost,
                result.Stream,
                _sessionId,
                content,
                attempts,
                duplicateBilling,
                weight,
                string.IsNullOrEmpty(_options.ApplicationName) ? null : _options.ApplicationName,
                string.IsNullOrEmpty(_options.Environment) ? null : _options.Environment,
                IdentityHash(RunesvanerAttributionKeys.Tenant),
                IdentityHash(RunesvanerAttributionKeys.UserId),
                _trace,
                _info.ParentRequestId ?? RunesvanerRequestContext.ActiveParentRequestId,
                rateLimit);

            try
            {
                _budget?.Observe(record);
            }
            catch (Exception)
            {
                // Budget reporting must never break the business request.
            }

            // Persistence must not run on the caller's thread: a slow disk or a contended database would
            // otherwise show up as provider latency, which is the exact measurement this project sells.
            // Synchronous stores still finish inline, which keeps the common in-process path allocation-free.
            Persist(record);
        }

        private (bool Keep, double Weight) EvaluateTailSampling(
            RunesvanerRequestResult result,
            CostBreakdown? cost)
        {
            var tail = _options.TailSampling;

            if (!tail.Enabled)
            {
                return (true, 1);
            }

            if (result.Status != RequestStatus.Ok)
            {
                return (true, 1);
            }

            if (tail.SlowThresholdUs > 0 && result.DurationUs >= tail.SlowThresholdUs)
            {
                return (true, 1);
            }

            if (tail.OverBudgetUsd is { } limit &&
                cost?.Total is { } total &&
                total >= limit)
            {
                return (true, 1);
            }

            if (tail.SampleRate >= 1)
            {
                return (true, 1);
            }

            if (tail.SampleRate <= 0)
            {
                return (false, 1);
            }

            return Random.Shared.NextDouble() < tail.SampleRate
                ? (true, 1 / tail.SampleRate)
                : (false, 1);
        }

        /// <summary>
        /// Records which estimator produced an estimated token count, so a reader can tell an invoiced
        /// figure from an approximation without re-deriving it from <c>usage.source</c>.
        /// </summary>
        /// <summary>
        /// Builds the recorded tag set: caller and integration tags, plus the attribution that only the
        /// recorder knows (application, environment, endpoint) and the estimator version, so a reader can
        /// tell an invoiced figure from an approximation without dereiving it from usage.source.
        /// </summary>
        /// <summary>
        /// Reads the ambient W3C identifiers. An absent activity reports all-zero identifiers, which are
        /// stored as null so a reader can tell "not traced" from "traced to zeros".
        /// </summary>
        private static RunesvanerTraceContext CaptureTrace()
        {
            var activity = Activity.Current;

            if (activity is null)
            {
                return default;
            }

            return new RunesvanerTraceContext(
                ZeroToNull(activity.TraceId.ToHexString()),
                ZeroToNull(activity.SpanId.ToHexString()),
                ZeroToNull(activity.ParentSpanId.ToHexString()));
        }

        private static string? ZeroToNull(string? hex)
            => string.IsNullOrEmpty(hex) || hex.Trim('0').Length == 0 ? null : hex.ToLowerInvariant();

        private void Persist(RunesvanerRequestRecord record)
        {
            ValueTask pending;

            try
            {
                pending = _store.WriteAsync(record);
            }
            catch (Exception)
            {
                _monitor.RecordFailed();
                _monitor.RecordDropped(RunesvanerDropReasons.WriteFailed);
                return;
            }

            if (pending.IsCompletedSuccessfully)
            {
                return;
            }

            if (pending.IsCompleted)
            {
                try
                {
                    pending.GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    _monitor.RecordFailed();
                    _monitor.RecordDropped(RunesvanerDropReasons.WriteFailed);
                }

                return;
            }

            _ = ObserveAsync(pending.AsTask());
        }

        private async Task ObserveAsync(Task write)
        {
            try
            {
                await write.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Collection must never break the business request, but a lost record has to be counted.
                _monitor.RecordFailed();
                _monitor.RecordDropped(RunesvanerDropReasons.WriteFailed);
            }
        }

        private Dictionary<string, string>? CompleteTags(RunesvanerUsage? usage)
        {
            Dictionary<string, string>? tags = null;

            void Add(string key, string? value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return;
                }

                tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                tags[key] = value!;
            }

            if (_info.Tags is { Count: > 0 } supplied)
            {
                tags = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var pair in supplied)
                {
                    // The identity keys only carry values to the hashed columns; the raw identifiers are never
                    // written into the record.
                    if (pair.Key == RunesvanerAttributionKeys.Tenant
                        || pair.Key == RunesvanerAttributionKeys.UserId)
                    {
                        continue;
                    }

                    tags[pair.Key] = pair.Value;
                }

                if (tags.Count == 0)
                {
                    tags = null;
                }
            }

            if (_evidenceTags is { Count: > 0 })
            {
                tags ??= new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var tag in _evidenceTags)
                {
                    tags[tag.Key] = tag.Value;
                }
            }

            // Application and environment are record columns with indexed storage, so they are not
            // duplicated into the tag bag.

            if (!string.IsNullOrEmpty(_info.Endpoint))
            {
                Add("endpoint", _info.Endpoint);
            }

            if (usage is { Source: UsageSource.Estimated or UsageSource.Mixed })
            {
                Add("tokens.estimator", _options.TokenEstimator?.Version);
            }

            return tags;
        }

        private CostBreakdown? CalculateCost(
            string? responseModel,
            RunesvanerUsage? usage)
        {
            if (usage is not { } currentUsage || _options.PricingTable is not { } table)
            {
                return null;
            }

            var provider = _info.Provider ?? _options.Provider;
            var model = _info.RequestModel ?? responseModel;
            PriceEntry? entry = null;

            if (!string.IsNullOrEmpty(provider) &&
                !string.IsNullOrEmpty(model) &&
                table.TryGet(provider, model, out var found))
            {
                entry = found;
            }

            return RunesvanerCostEngine.Calculate(
                currentUsage,
                entry,
                table.Version,
                table.Currency);
        }

        public void Dispose()
            => Complete(new RunesvanerRequestResult(
                RequestStatus.Unknown,
                Microseconds(Stopwatch.GetElapsedTime(_startTimestamp)),
                null));

        private static long Microseconds(TimeSpan elapsed) => elapsed.Ticks / 10;
    }
}