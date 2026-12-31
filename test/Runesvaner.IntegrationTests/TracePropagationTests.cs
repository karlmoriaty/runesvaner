using System.Diagnostics;
using System.Net;
using Runesvaner;
using Runesvaner.Http;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Covers the downstream half of docs/06-observability-model.md §13: the captured call has to carry its W3C
/// context to the provider, without stealing a trace the caller already owns.
/// </summary>
public sealed class TracePropagationTests
{
    [Fact]
    public async Task HandlerPropagatesTheAmbientTrace()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using (listener)
        using (var source = new ActivitySource($"runesvaner.propagation.{Guid.NewGuid():N}"))
        using (var activity = source.StartActivity("call"))
        {
            Assert.NotNull(activity);

            var inner = new RecordingHandler();
            using var invoker = new HttpMessageInvoker(new RunesvanerHttpHandler(inner));

            using (Scope())
            {
                var response = await invoker.SendAsync(
                    new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat"),
                    TestContext.Current.CancellationToken);
                Assert.NotNull(response);
            }

            Assert.NotNull(inner.LastTraceparent);
            Assert.StartsWith(
                string.Concat("00-", activity!.TraceId.ToHexString().ToLowerInvariant()),
                inner.LastTraceparent,
                StringComparison.Ordinal);
            Assert.EndsWith("-01", inner.LastTraceparent, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HandlerKeepsATraceparentTheCallerAlreadySet()
    {
        var inner = new RecordingHandler();
        using var invoker = new HttpMessageInvoker(new RunesvanerHttpHandler(inner));

        var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat");
        message.Headers.TryAddWithoutValidation("traceparent", "00-cccc-dddd-01");

        using (Scope())
        {
            await invoker.SendAsync(message, TestContext.Current.CancellationToken);
        }

        Assert.Equal("00-cccc-dddd-01", inner.LastTraceparent);
    }

    [Fact]
    public async Task HandlerAddsNoHeaderWhenNothingIsTraced()
    {
        var inner = new RecordingHandler();
        using var invoker = new HttpMessageInvoker(new RunesvanerHttpHandler(inner));

        using (Scope())
        {
            await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat"),
                TestContext.Current.CancellationToken);
        }

        Assert.Null(inner.LastTraceparent);
    }

    private static IDisposable Scope()
    {
        var recorder = new RunesvanerRecorder(new InMemoryRunesvanerStore(), new RunesvanerOptions());
        var request = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            "test",
            "model-1",
            null));

        return new ScopePair(request);
    }

    private sealed class ScopePair(IRunesvanerRequest request) : IDisposable
    {
        private readonly IDisposable _context = RunesvanerRequestContext.Begin(request);

        public void Dispose()
        {
            _context.Dispose();
            request.Dispose();
        }
    }

    private sealed class RecordingHandler : System.Net.Http.HttpMessageHandler
    {
        public string? LastTraceparent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            request.Headers.TryGetValues("traceparent", out var values);
            LastTraceparent = values?.FirstOrDefault();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            });
        }
    }
}
