using System.Net;
using System.Net.Http.Headers;
using Runesvaner;
using Runesvaner.Http;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Covers docs/14-hidden-requirements.md H-19: the transport has to prove how many attempts a call took and
/// whether a retry can have been billed twice, which no decorator can observe on its own.
/// </summary>
public sealed class HttpRetryEvidenceTests
{
    [Fact]
    public async Task RateLimitRetryCountsAttemptsWithoutClaimingDoubleBilling()
    {
        var record = await CaptureAsync(HttpStatusCode.TooManyRequests, requestId: "req-429");

        Assert.Equal(2, record.Attempt);

        // The provider rejected the call before inference, so the failed attempt is not a duplicate charge.
        Assert.False(record.PossibleDuplicateBilling);
        Assert.Equal("429", record.Tags!["http.retriedStatus"]);
        // A rate limit rejection is known unbilled (docs/06-observability-model.md §7.3).
        Assert.Equal("not_billed", record.Tags!["billing.status"]);

        // The stub sent Retry-After: 5ms, so the number the provider asked for is recorded next to the
        // interval that was actually waited.
        Assert.Equal("5ms", record.Tags!["http.retryAfter"]);
        Assert.Equal("req-429", record.Tags!["provider.requestId"]);
        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.RetryWait);
    }

    [Fact]
    public async Task ServerErrorRetryIsFlaggedAsPossibleDuplicateBilling()
    {
        var record = await CaptureAsync(HttpStatusCode.InternalServerError, requestId: "req-500");

        Assert.Equal(2, record.Attempt);
        Assert.True(record.PossibleDuplicateBilling);
        Assert.Equal("500", record.Tags!["http.retriedStatus"]);
        // A 5xx can follow a finished generation, so the billing status is unknown and the record is flagged.
        Assert.Equal("unknown", record.Tags!["billing.status"]);
        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.RetryWait);
    }

    [Fact]
    public async Task TwoSuccessfulCallsAreNotRetries()
    {
        // A tool loop issues several provider calls inside one scope. Counting those as attempts would
        // invent spend that never happened.
        var record = await CaptureAsync(HttpStatusCode.OK, requestId: null, secondStatus: HttpStatusCode.OK);

        Assert.Equal(1, record.Attempt);
        Assert.False(record.PossibleDuplicateBilling);
        Assert.True(record.Tags is null || !record.Tags.ContainsKey("http.retriedStatus"));
    }

    [Fact]
    public async Task AFailingAttemptThatIsNeverRetriedCountsOnce()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   "test",
                   "model-1",
                   null)))
        using (RunesvanerRequestContext.Begin(request))
        {
            var handler = new RunesvanerHttpHandler(new StubHandler(HttpStatusCode.ServiceUnavailable));
            using var invoker = new HttpMessageInvoker(handler);

            var response = await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat"),
                TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            request.Complete(new RunesvanerRequestResult(RequestStatus.Error, 5_000, null));
        }

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        // No retry followed, so there is nothing to flag even though the status was billable.
        Assert.Equal(1, record.Attempt);
        Assert.False(record.PossibleDuplicateBilling);
    }

    [Fact]
    public async Task RetryWaitSegmentMeasuresTheGapBetweenAttempts()
    {
        var record = await CaptureAsync(
            HttpStatusCode.RequestTimeout,
            requestId: null,
            delayBetweenAttempts: TimeSpan.FromMilliseconds(60));

        var retryWait = Assert.Single(record.Segments, segment => segment.Kind == SegmentKind.RetryWait);

        // The segment must sit after the failed attempt, last about as long as the caller really waited, and
        // stay inside the request, otherwise the waterfall cannot explain where the time went.
        Assert.True(retryWait.StartOffsetUs > 0, $"offset {retryWait.StartOffsetUs}");
        Assert.True(retryWait.DurationUs >= 20_000, $"waited {retryWait.DurationUs}us");
        Assert.True(
            retryWait.StartOffsetUs + retryWait.DurationUs <= record.DurationUs,
            $"retry wait ends at {retryWait.StartOffsetUs + retryWait.DurationUs}us of {record.DurationUs}us");
        Assert.False(retryWait.Estimated);
        Assert.Equal(SegmentMeasurement.Derived, retryWait.Measurement);
    }

    private static async Task<RunesvanerRequestRecord> CaptureAsync(
        HttpStatusCode firstStatus,
        string? requestId,
        HttpStatusCode? secondStatus = null,
        TimeSpan? delayBetweenAttempts = null)
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
                   RunesvanerOperation.Chat,
                   "test",
                   "model-1",
                   null)))
        using (RunesvanerRequestContext.Begin(request))
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var handler = new RunesvanerHttpHandler(
                new StubHandler(firstStatus, secondStatus ?? HttpStatusCode.OK, requestId));
            using var invoker = new HttpMessageInvoker(handler);

            var first = await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat"),
                TestContext.Current.CancellationToken);
            Assert.Equal(firstStatus, first.StatusCode);

            if (delayBetweenAttempts is { } delay)
            {
                await Task.Delay(delay, TestContext.Current.CancellationToken);
            }

            var second = await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat"),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            // The recorded duration must come from the same clock as the segments, or an assertion about
            // segment placement compares fiction against measurement.
            request.Complete(new RunesvanerRequestResult(
                RequestStatus.Ok,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks / 10,
                null));
        }

        return Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _first;
        private readonly HttpStatusCode _second;
        private readonly string? _requestId;
        private int _calls;

        public StubHandler(HttpStatusCode status)
            : this(status, status, null)
        {
        }

        public StubHandler(HttpStatusCode first, HttpStatusCode second, string? requestId)
        {
            _first = first;
            _second = second;
            _requestId = requestId;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var status = Interlocked.Increment(ref _calls) == 1 ? _first : _second;
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"ok\":true}"),
            };

            if (_requestId is not null)
            {
                response.Headers.TryAddWithoutValidation("x-request-id", _requestId);
            }

            if (status == HttpStatusCode.TooManyRequests)
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(5));
            }

            return Task.FromResult(response);
        }
    }
}
