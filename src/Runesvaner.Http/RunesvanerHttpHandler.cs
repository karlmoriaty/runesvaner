using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Runesvaner.Http;

/// <summary>HTTP handler that records queue, connect, upload, provider wait, and generation segments.</summary>
/// <remarks>
/// <para>
/// Attempt counting relies on seeing every transmission enter <see cref="SendAsync"/>. A retry policy placed
/// <b>outside</b> this handler (between the client and this handler) retries through it and is counted
/// automatically. A retry handler placed <b>inside</b> it - closer to the transport - hides its retries behind
/// one send and is not counted; the same is true of retries <c>SocketsHttpHandler</c> performs on its own,
/// such as a reconnect after a reset connection. See docs/07-api-design.md §8.6 for the order diagram and the
/// escape hatch for pipelines where the retry policy must stay underneath.
/// </para>
/// </remarks>
public sealed class RunesvanerHttpHandler : DelegatingHandler
{
    private readonly RunesvanerHeaderPolicy? _headers;
    private readonly ConditionalWeakTable<IRunesvanerRequest, HeaderBudget> _budgets = new();

    /// <summary>Creates a handler with a preconfigured SocketsHttpHandler.</summary>
    public RunesvanerHttpHandler()
        : this(CreateSocketsHandler(), headers: null)
    {
    }

    /// <summary>Creates a handler around an existing inner handler.</summary>
    /// <param name="innerHandler">
    /// The transport to wrap, or a custom transport that does not retry. Put retry policies <b>outside</b> this
    /// handler so each retry crosses <see cref="SendAsync"/> again; retries inside a handler below it are
    /// invisible to attempt counting unless that handler reports them as described in docs/07-api-design.md §8.6.
    /// </param>
    public RunesvanerHttpHandler(HttpMessageHandler innerHandler)
        : this(innerHandler, headers: null)
    {
    }

    /// <summary>
    /// Creates a handler that also stores the headers the supplied policy allows.
    /// </summary>
    /// <param name="innerHandler">The transport to wrap.</param>
    /// <param name="headers">
    /// Which headers may be stored, or null to store none. Nothing is collected unless a name is listed:
    /// headers carry credentials and identifiers, and this transport is used by SDKs the caller does not own
    /// (docs/09-security-privacy.md §3.3).
    /// </param>
    public RunesvanerHttpHandler(HttpMessageHandler innerHandler, RunesvanerHeaderPolicy? headers)
        : base(innerHandler)
    {
        _headers = headers;
    }

    /// <summary>Creates a SocketsHttpHandler whose connect callback records DNS and TCP time.</summary>
    /// <param name="enableTlsProbe">Enables an estimated TLS segment from certificate validation.</param>
    /// <param name="validateCertificate">Optional certificate validation callback preserved by the probe.</param>
    public static SocketsHttpHandler CreateSocketsHandler(
        bool enableTlsProbe = false,
        RemoteCertificateValidationCallback? validateCertificate = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync
        };

        if (enableTlsProbe)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
                {
                    RecordTlsSegment();

                    return validateCertificate is null
                        ? errors == SslPolicyErrors.None
                        : validateCertificate(sender, certificate, chain, errors);
                }
            };
        }

        return handler;
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var recorderRequest = RunesvanerRequestContext.Request;
        var offsetUs = RunesvanerRequestContext.ElapsedMicroseconds(started);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);

        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        var tcpCompleted = Stopwatch.GetTimestamp();
        RunesvanerRequestContext.SetTcpCompleted(tcpCompleted);

        if (recorderRequest is not null)
        {
            var endUs = RunesvanerRequestContext.ElapsedMicroseconds(tcpCompleted);
            recorderRequest.RecordSegment(new RunesvanerSegment(
                SegmentKind.Connect,
                offsetUs,
                Math.Max(1, endUs - offsetUs),
                false,
                SegmentMeasurement.Stopwatch));
        }

        return new NetworkStream(socket, ownsSocket: true);
    }

    private static void RecordTlsSegment()
    {
        var recorderRequest = RunesvanerRequestContext.Request;

        if (recorderRequest is null ||
            !RunesvanerRequestContext.TryGetTcpCompleted(out var tcpCompleted))
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var offsetUs = RunesvanerRequestContext.ElapsedMicroseconds(tcpCompleted);
        var durationUs = Math.Max(
            1,
            (now - tcpCompleted) * 1_000_000 / Stopwatch.Frequency);

        recorderRequest.RecordSegment(new RunesvanerSegment(
            SegmentKind.Tls,
            offsetUs,
            durationUs,
            true,
            SegmentMeasurement.Derived));
    }

    /// <summary>Records segments around the inner handler send.</summary>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var recorderRequest = RunesvanerRequestContext.Request;

        if (recorderRequest is null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var handlerStart = Stopwatch.GetTimestamp();
        var handlerOffsetUs = RunesvanerRequestContext.ElapsedMicroseconds(handlerStart);

        // A second send on the same scope means the previous attempt failed and the client retried, which is
        // the only reliable place to see it: SDK retry policies are invisible to the decorators.
        RecordRetryEvidence(recorderRequest, handlerOffsetUs);

        recorderRequest.RecordSegment(new RunesvanerSegment(
            SegmentKind.Queue,
            0,
            Math.Max(1, handlerOffsetUs),
            false,
            SegmentMeasurement.Stopwatch));

        long uploadStart = 0;
        long uploadEnd = 0;

        if (request.Content is not null)
        {
            request.Content = new MeasuringContent(
                request.Content,
                () => uploadStart = Stopwatch.GetTimestamp(),
                () => uploadEnd = Stopwatch.GetTimestamp());
        }

        // Asked for before the trace header is added, so what gets stored is what the application sent rather
        // than what this handler injected into it.
        CaptureHeaders(
            recorderRequest,
            request.Headers,
            request.Content?.Headers,
            RunesvanerHeaderDirection.Request);

        InjectTraceparent(request);

        var response = await base
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        var headersTimestamp = Stopwatch.GetTimestamp();
        var headersOffsetUs = RunesvanerRequestContext.ElapsedMicroseconds(headersTimestamp);

        ObserveAttempt(recorderRequest, response, headersOffsetUs, headersTimestamp);

        // Quota evidence is parsed whether or not the operator allowlisted any header: the record stores numbers
        // the provider published about its own allowance, which docs/09-security-privacy.md does not classify as
        // sensitive, while the untouched header strings remain behind the §3.3 allowlist.
        if (ReadRateLimit(response) is { } rateLimit)
        {
            recorderRequest.RecordRateLimitIfSupported(rateLimit);
        }

        CaptureHeaders(
            recorderRequest,
            response.Headers,
            response.Content?.Headers,
            RunesvanerHeaderDirection.Response);

        if (uploadStart != 0 && uploadEnd != 0)
        {
            var uploadStartUs = RunesvanerRequestContext.ElapsedMicroseconds(uploadStart);
            var uploadEndUs = RunesvanerRequestContext.ElapsedMicroseconds(uploadEnd);

            recorderRequest.RecordSegment(new RunesvanerSegment(
                SegmentKind.Upload,
                uploadStartUs,
                Math.Max(1, uploadEndUs - uploadStartUs),
                false,
                SegmentMeasurement.Stopwatch));

            recorderRequest.RecordSegment(new RunesvanerSegment(
                SegmentKind.ProviderQueue,
                uploadEndUs,
                Math.Max(1, headersOffsetUs - uploadEndUs),
                false,
                SegmentMeasurement.Stopwatch));
        }
        else
        {
            recorderRequest.RecordSegment(new RunesvanerSegment(
                SegmentKind.ProviderQueue,
                handlerOffsetUs,
                Math.Max(1, headersOffsetUs - handlerOffsetUs),
                false,
                SegmentMeasurement.Stopwatch));
        }

        if (response.Content is not null)
        {
            var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            var timingStream = new TimingStream(
                stream,
                recorderRequest,
                headersTimestamp,
                headersOffsetUs);

            var content = new StreamContent(timingStream);

            foreach (var header in response.Content.Headers)
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content = content;
        }

        return response;
    }

    /// <summary>
    /// Watches each transport attempt inside the active scope: the status that made the client retry, the
    /// delay it asked for, and the identifier needed to reconcile the same call on a provider invoice.
    /// </summary>
    private static void ObserveAttempt(
        IRunesvanerRequest request,
        HttpResponseMessage response,
        long attemptOffsetUs,
        long attemptTimestamp)
    {
        if (TryReadHeader(response.Headers, ProviderRequestIdHeaders, out var requestId))
        {
            request.RecordTagIfSupported("provider.requestId", requestId);
        }

        if (!HttpAttempts.IsRetryableFailure(response.StatusCode))
        {
            FailedAttempts.Remove(request);
            return;
        }

        var status = (int)response.StatusCode;

        var attempt = new FailedAttempt(
            status,
            attemptOffsetUs,
            attemptTimestamp,
            response.Headers.RetryAfter?.Delta);

        // A conditional weak table ties the pending failure to the scope that produced it and drops the
        // entry once the scope is collected, so an abandoned request cannot leak transport state.
        // Replace rather than update: only the last failed attempt of a scope can become a retry.
        FailedAttempts.Remove(request);
        FailedAttempts.Add(request, attempt);
    }

    private static void RecordRetryEvidence(IRunesvanerRequest request, long retryOffsetUs)
    {
        if (!FailedAttempts.TryGetValue(request, out var failed))
        {
            return;
        }

        FailedAttempts.Remove(request);

        var waited = TimeSpan.FromTicks(
            Math.Max(0, (retryOffsetUs - failed.OffsetUs) * 10));

        request.RecordRetryIfSupported(
            failed.StatusCode,
            failed.RetryAfter,
            waited,
            failed.OffsetUs,
            // A 429 means the provider rejected the request before running the model; a 5xx or a timeout
            // happened after inference may have started, so the retry has to be treated as double billing.
            failed.ProbablyBilled);
    }

    /// <summary>
    /// Writes the W3C trace context onto the outgoing request, so the receiving service and any spans it
    /// produces join this capture instead of starting an unrelated trace
    /// (docs/05-technical-design.md §9.2, docs/06-observability-model.md §13).
    /// A header the caller already set is left untouched: that caller owns the trace.
    /// </summary>
    private static void InjectTraceparent(HttpRequestMessage request)
    {
        if (request.Headers.Contains(TraceparentHeader))
        {
            return;
        }

        var activity = Activity.Current;

        // Only a W3C activity has identifiers that fit the header; hierarchical-format ids cannot be mapped.
        if (activity is null || activity.IdFormat != ActivityIdFormat.W3C)
        {
            return;
        }

        var sampled = (activity.ActivityTraceFlags & ActivityTraceFlags.Recorded) != 0 ? "01" : "00";

        request.Headers.TryAddWithoutValidation(
            TraceparentHeader,
            string.Concat(
                "00-",
                activity.TraceId.ToHexString().ToLowerInvariant(),
                "-",
                activity.SpanId.ToHexString().ToLowerInvariant(),
                "-",
                sampled));
    }

    /// <summary>
    /// Stores the allowlisted headers of one message as tags, scrubbed and bounded.
    /// </summary>
    private void CaptureHeaders(
        IRunesvanerRequest scope,
        HttpHeaders? primary,
        HttpHeaders? content,
        RunesvanerHeaderDirection direction)
    {
        if (_headers is null or { IsEmpty: true })
        {
            return;
        }

        var budget = _budgets.GetValue(scope, _ => new HeaderBudget(_headers.MaxValues));

        foreach (var source in new[] { primary, content })
        {
            if (source is null)
            {
                continue;
            }

            foreach (var header in source)
            {
                var tag = _headers.TagName(direction, header.Key);

                if (tag is null || !budget.TryReserve())
                {
                    continue;
                }

                // Every value of the header, joined: a dropped second value would look like evidence that the
                // provider sent one, and the length bound still applies after the join.
                var joined = string.Join(
                    ", ",
                    header.Value.Where(value => !string.IsNullOrWhiteSpace(value)));

                var value = _headers.Value(joined);

                if (value is not null)
                {
                    scope.RecordTagIfSupported(tag, value);
                }
            }
        }
    }

    /// <summary>How many headers one request scope may store.</summary>
    private sealed class HeaderBudget
    {
        private readonly int _limit;
        private int _used;

        public HeaderBudget(int limit)
        {
            _limit = limit;
        }

        public bool TryReserve()
            => Interlocked.Increment(ref _used) <= _limit;
    }

    /// <summary>
    /// Reads the quota fields a response carried, from both header collections.
    /// </summary>
    private static RunesvanerRateLimit? ReadRateLimit(HttpResponseMessage response)
    {
        var candidates = CollectRateLimitHeaders(response);

        return candidates.Count == 0 ? null : RunesvanerRateLimit.FromHeaders(candidates);
    }

    private static List<KeyValuePair<string, string?>> CollectRateLimitHeaders(HttpResponseMessage response)
    {
        var candidates = new List<KeyValuePair<string, string?>>();

        Append(candidates, response.Headers);
        Append(candidates, response.Content?.Headers);

        return candidates;
    }

    private static void Append(List<KeyValuePair<string, string?>> into, HttpHeaders? source)
    {
        if (source is null)
        {
            return;
        }

        foreach (var header in source)
        {
            // Filtered before joining so the ordinary headers of a large response never get materialized twice.
            if (!RunesvanerRateLimit.IsRateLimitName(header.Key)
                && !string.Equals(header.Key, "Retry-After", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            into.Add(new KeyValuePair<string, string?>(header.Key, string.Join(", ", header.Value)));
        }
    }

    private static bool TryReadHeader(
        HttpHeaders headers,
        string[] names,
        out string value)
    {
        foreach (var name in names)
        {
            if (headers.TryGetValues(name, out var values))
            {
                foreach (var candidate in values)
                {
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        value = candidate;
                        return true;
                    }
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private sealed record FailedAttempt(
        int StatusCode,
        long OffsetUs,
        long Timestamp,
        TimeSpan? RetryAfter)
    {
        /// <summary>Gets whether a retry of this attempt must be counted as possible double billing.</summary>
        public bool ProbablyBilled => HttpAttempts.ProbablyBilled(StatusCode);
    }

    private static readonly ConditionalWeakTable<IRunesvanerRequest, FailedAttempt> FailedAttempts = new();

    private const string TraceparentHeader = "traceparent";

    private static readonly string[] ProviderRequestIdHeaders =
    [
        "x-request-id",
        "request-id",
        "x-ms-request-id",
        "x-ms-correlation-request-id",
        "x-amzn-requestid",
        "x-openscience-request-id",
        "ms-azureopenai-request-id",
        "anthropic-request-id",
        "x-railway-request-id",
    ];

    private sealed class MeasuringContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action _onStart;
        private readonly Action _onEnd;

        public MeasuringContent(HttpContent inner, Action onStart, Action onEnd)
        {
            _inner = inner;
            _onStart = onStart;
            _onEnd = onEnd;

            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context)
        {
            _onStart();

            try
            {
                await _inner.CopyToAsync(stream).ConfigureAwait(false);
            }
            finally
            {
                _onEnd();
            }
        }

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            _onStart();

            try
            {
                await _inner.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _onEnd();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is { } contentLength)
            {
                length = contentLength;
                return true;
            }

            length = 0;
            return false;
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            => _inner.ReadAsStream(cancellationToken);

        protected override Task<Stream> CreateContentReadStreamAsync()
            => _inner.ReadAsStreamAsync();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => _inner.ReadAsStreamAsync(cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class TimingStream : Stream
    {
        private readonly Stream _inner;
        private readonly IRunesvanerRequest _request;
        private readonly long _headersTimestamp;
        private readonly long _headersOffsetUs;
        private readonly object _gate = new();
        private bool _completed;

        public TimingStream(
            Stream inner,
            IRunesvanerRequest request,
            long headersTimestamp,
            long headersOffsetUs)
        {
            _inner = inner;
            _request = request;
            _headersTimestamp = headersTimestamp;
            _headersOffsetUs = headersOffsetUs;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            HandleRead(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            HandleRead(read);
            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin)
            => _inner.Seek(offset, origin);

        public override void SetLength(long value)
            => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        public override void Flush()
            => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken)
            => _inner.FlushAsync(cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void HandleRead(int read)
        {
            if (read != 0)
            {
                return;
            }

            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
            }

            var durationUs = Stopwatch.GetElapsedTime(_headersTimestamp).Ticks / 10;

            _request.RecordSegment(new RunesvanerSegment(
                SegmentKind.Generation,
                _headersOffsetUs,
                Math.Max(1, durationUs),
                false,
                SegmentMeasurement.Stopwatch));
        }
    }
}