using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Runesvaner;
using Runesvaner.Http;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Captures headers through a real HTTP exchange, because the interesting behaviour is the order of checks at
/// the boundary: what the application allowed, what the denylist forbids, what the redactor changed, and how
/// many of them fit (docs/09-security-privacy.md §3.3, issue #34).
/// </summary>
public sealed class HeaderCaptureTests
{
    [Fact]
    public async Task AllowlistedResponseHeaderIsStoredUnderItsDirectionTag()
    {
        var record = await CaptureAsync(
            ["x-ratelimit-remaining"],
            [],
            ["x-ratelimit-remaining: 7"]);

        Assert.Equal("7", record.Tags!["header.response.x-ratelimit-remaining"]);
    }

    [Fact]
    public async Task RequestAndResponseValuesOfOneNameDoNotOverwriteEachOther()
    {
        // This is why the tag carries a direction. With a single namespace the later write would win and the
        // record would claim the provider echoed what the client sent.
        var record = await CaptureAsync(
            ["x-trace"],
            ["x-trace: sent-by-app"],
            ["x-trace: returned-by-provider"]);

        Assert.Equal("sent-by-app", record.Tags!["header.request.x-trace"]);
        Assert.Equal("returned-by-provider", record.Tags["header.response.x-trace"]);
    }

    [Fact]
    public async Task DenylistedHeadersCannotBeStoredEvenWhenExplicitlyAllowlisted()
    {
        // x-ordinary is listed alongside the three refusals so the test proves the denylist is selective
        // rather than switchboarding the whole feature off.
        var record = await CaptureAsync(
            ["authorization", "cookie", "set-cookie", "x-ordinary"],
            ["Authorization: Bearer supersecret-token-value", "Cookie: session=abcdef", "Proxy-Authorization: Basic zz"],
            ["X-Ordinary: fine", "Set-Cookie: session=abcdef"]);

        Assert.DoesNotContain(record.Tags!.Keys, key => key.Contains("authorization", StringComparison.Ordinal));
        Assert.DoesNotContain(record.Tags.Keys, key => key.Contains("cookie", StringComparison.Ordinal));

        // The ordinary diagnostic value the same exchange offered is unaffected by the refusals.
        Assert.Equal("fine", record.Tags["header.response.x-ordinary"]);
    }

    [Fact]
    public async Task UnnamedHeadersAreNotStored()
    {
        var record = await CaptureAsync(
            ["x-wanted"],
            ["x-wanted: sent"],
            ["x-wanted: yes", "x-unwanted: no"]);

        Assert.Equal("yes", record.Tags!["header.response.x-wanted"]);
        Assert.Equal("sent", record.Tags["header.request.x-wanted"]);
        Assert.DoesNotContain(record.Tags.Keys, key => key.Contains("unwanted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DefaultConfigurationStoresNoHeaderTagsAtAll()
    {
        var record = await CaptureAsync(
            headers: null,
            requestHeaders: ["x-trace: sent"],
            responseHeaders: ["x-ratelimit-remaining: 7"]);

        Assert.DoesNotContain(
            (IEnumerable<string>?)record.Tags?.Keys ?? [],
            key => key.StartsWith("header.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LongWireValuesAreBoundedAndSaySo()
    {
        var longValue = new string('v', 1_000);

        var record = await CaptureAsync(
            ["x-long"],
            [],
            [$"x-long: {longValue}"],
            maxValueLength: 32);

        var stored = record.Tags!["header.response.x-long"];

        Assert.Equal(32 + RunesvanerHeaderPolicy.TruncatedMarker.Length, stored.Length);
        Assert.EndsWith(RunesvanerHeaderPolicy.TruncatedMarker, stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScanningForCredentialShapesAppliesToWireValues()
    {
        var record = await CaptureAsync(
            ["x-debug"],
            [],
            ["x-debug: upstream key=sk-proj-abcdefghijklmnop1234 for tenant acme"]);

        var stored = record.Tags!["header.response.x-debug"];

        Assert.DoesNotContain("sk-proj-abcdefghijklmnop1234", stored, StringComparison.Ordinal);
        Assert.Contains("tenant acme", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyTheConfiguredNumberOfHeadersIsStored()
    {
        var names = new[] { "x-a", "x-b", "x-c", "x-d", "x-e", "x-f" };

        var record = await CaptureAsync(
            names,
            [],
            names.Select((name, index) => $"{name}: {index.ToString(CultureInfo.InvariantCulture)}").ToArray(),
            maxValues: 2);

        var stored = record.Tags!.Keys.Where(key => key.StartsWith("header.", StringComparison.Ordinal)).ToArray();

        Assert.Equal(2, stored.Length);
    }

    [Fact]
    public async Task MultipleValuesOfOneHeaderAreStoredTogether()
    {
        var record = await CaptureAsync(
            ["x-multi"],
            [],
            ["x-multi: first", "x-multi: second"]);

        Assert.Equal(
            "first, second",
            string.Join(", ", record.Tags!["header.response.x-multi"].Split(", ", StringSplitOptions.RemoveEmptyEntries)));
    }

    private static async Task<RunesvanerRequestRecord> CaptureAsync(
        string[]? headers,
        string[] requestHeaders,
        string[] responseHeaders,
        bool allowResponse = true,
        int maxValues = 32,
        int maxValueLength = 512)
    {
        await using var server = new HeaderServer(responseHeaders);

        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());

        var policy = headers is null
            ? null
            : new RunesvanerHeaderPolicy(
                requestHeaders: headers,
                responseHeaders: allowResponse ? headers : [],
                maxValues: maxValues,
                maxValueLength: maxValueLength);

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            "test",
            "model-1",
            null)))
        {
            using (RunesvanerRequestContext.Begin(request))
            {
                using var client = policy is null
                    ? new HttpClient(new RunesvanerHttpHandler())
                    : new HttpClient(new RunesvanerHttpHandler(RunesvanerHttpHandler.CreateSocketsHandler(), policy));

                using var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };

                foreach (var header in requestHeaders)
                {
                    var split = header.IndexOf(": ", StringComparison.Ordinal);
                    message.Headers.TryAddWithoutValidation(
                        header[..split],
                        header[(split + 2)..]);
                }

                using var response = await client.SendAsync(
                    message,
                    TestContext.Current.CancellationToken);
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            }

            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 5_000, null));
        }

        // The in-memory store exposes its contents through the query surface, which is how every caller sees it.
        var written = await ((IRunesvanerQueryStore)store)
            .ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken);

        return Assert.Single(written);
    }

    /// <summary>Minimal HTTP/1.1 responder on loopback, so the header cases stay readable.</summary>
    private sealed class HeaderServer
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _server;
        private readonly string[] _responseHeaders;

        public HeaderServer(string[] responseHeaders)
        {
            _responseHeaders = responseHeaders;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _server = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();

            try
            {
                await _server;
            }
            catch (Exception)
            {
                // A client that walked away mid-assertion is not a test failure.
            }
        }

        private async Task ServeAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var buffer = new byte[8_192];
            var total = 0;
            var headerEnd = -1;

            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total));
                if (read == 0)
                {
                    return;
                }

                total += read;
                headerEnd = Encoding.ASCII.GetString(buffer, 0, total).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }

            const string Body = "ok";

            var headers = string.Concat(_responseHeaders.Select(header => header + "\r\n"));

            var response =
                $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {Encoding.UTF8.GetByteCount(Body)}\r\n"
                + headers
                + "Connection: close\r\n\r\n"
                + Body;

            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
            await stream.FlushAsync();
        }
    }
}
