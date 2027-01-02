using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Runesvaner;
using Runesvaner.Http;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Carries issue #21's acceptance: two rate-limited responses must be readable as structured evidence on the
/// record, and that evidence has to survive the storage round trip. The raw header strings stay behind the §3.3
/// allowlist, which is what makes the numbers safe to store by default.
/// </summary>
public sealed class RateLimitEvidenceTests
{
    private const string QuotaResponse =
        """
        x-ratelimit-limit-requests: 500
        x-ratelimit-remaining-requests: 307
        x-ratelimit-limit-tokens: 200000
        x-ratelimit-remaining-tokens: 144000
        retry-after: 3
        """;

    [Fact]
    public async Task QuotaHeadersReachTheRecordAsStructuredEvidence()
    {
        var record = await CaptureAsync(QuotaResponse, policy: null);

        var limit = record.RateLimit;

        Assert.NotNull(limit);

        // Four quota fields; Retry-After is kept apart because it is a directive, not an allowance.
        Assert.Equal(4, limit!.Fields.Count);
        Assert.Equal(TimeSpan.FromSeconds(3), limit.RetryAfter);

        Assert.Equal(
            307L,
            limit.Fields.Single(entry => entry.Name == "x-ratelimit-remaining-requests").Numeric);

        Assert.True(limit.TryRemainingFraction(out var fraction, out var tier));
        Assert.Equal("x-ratelimit-remaining-requests", tier);
        Assert.Equal(307d / 500d, fraction!.Value, 6);
    }

    [Fact]
    public async Task NumbersAreStoredWithoutTheRawHeaderStrings()
    {
        // The default an operator gets: the quota reading exists, the untouched headers do not
        // (docs/09-security-privacy.md §6.2 lists header originals as not exported by default).
        var record = await CaptureAsync(QuotaResponse, policy: null);

        Assert.NotNull(record.RateLimit);
        Assert.DoesNotContain(
            (IEnumerable<string>?)record.Tags?.Keys ?? [],
            key => key.StartsWith("header.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAllowlistedQuotaHeaderIsStoredAlongsideTheNumbers()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["x-ratelimit-remaining-requests"]);

        var record = await CaptureAsync(QuotaResponse, policy);

        Assert.NotNull(record.RateLimit);
        Assert.Equal("307", record.Tags!["header.response.x-ratelimit-remaining-requests"]);
    }

    [Fact]
    public async Task TheLastRateLimitedResponseIsTheOneReported()
    {
        // Two quota responses happen when an SDK retries inside one scope: the caller's standing is what the
        // final response said, so an earlier allowance must not survive into the record.
        await using var rejected = new QuotaServer(
            "x-ratelimit-limit-requests: 500\r\nx-ratelimit-remaining-requests: 300");
        var first = new InMemoryRunesvanerStore();
        await CaptureOnceAsync(first, rejected.Port);

        await using var exhausted = new QuotaServer(
            "x-ratelimit-limit-requests: 500\r\nx-ratelimit-remaining-requests: 0");
        var second = new InMemoryRunesvanerStore();
        await CaptureOnceAsync(second, exhausted.Port);

        var firstStanding = Assert.Single(await RecordsAsync(first)).RateLimit;
        var secondStanding = Assert.Single(await RecordsAsync(second)).RateLimit;

        Assert.NotNull(firstStanding);
        Assert.NotNull(secondStanding);
        Assert.False(firstStanding!.Throttled);
        Assert.True(secondStanding!.Throttled);
    }

    [Fact]
    public async Task EvidenceSurvivesTheJsonlRoundTrip()
    {
        var directory = CreateDirectory();
        var record = await CaptureAsync(QuotaResponse, policy: null);

        var writer = new JsonlRunesvanerStore(directory);
        await writer.WriteAsync(record, TestContext.Current.CancellationToken);

        var read = Assert.Single(JsonlRunesvanerStore.ReadAll(directory));

        Assert.NotNull(read.RateLimit);
        Assert.Equal(4, read.RateLimit!.Fields.Count);
        Assert.Equal(TimeSpan.FromSeconds(3), read.RateLimit.RetryAfter);
        Assert.Equal(
            307L,
            read.RateLimit.Fields.Single(entry => entry.Name == "x-ratelimit-remaining-requests").Numeric);

        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task EvidenceSurvivesTheSqliteRoundTrip()
    {
        var path = Path.Combine(CreateDirectory(), "ratelimit.db");
        var record = await CaptureAsync(QuotaResponse, policy: null);

        using (var store = new SqliteRunesvanerStore(path))
        {
            await store.WriteAsync(record, TestContext.Current.CancellationToken);
            await store.FlushAsync(TestContext.Current.CancellationToken);
        }

        using (var reopened = new SqliteRunesvanerStore(path))
        {
            var read = Assert.Single(
                await reopened.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

            Assert.NotNull(read.RateLimit);
            Assert.Equal(record.RateLimit!.Fields.Count, read.RateLimit.Fields.Count);
            Assert.Equal(record.RateLimit.RetryAfter, read.RateLimit.RetryAfter);
        }

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public async Task AnUncappedResponseRecordsNoEvidence()
    {
        var record = await CaptureAsync(string.Empty, policy: null);

        Assert.Null(record.RateLimit);
    }

    private static async Task<RunesvanerRequestRecord> CaptureAsync(string headers, RunesvanerHeaderPolicy? policy)
    {
        var store = new InMemoryRunesvanerStore();

        await using var server = new QuotaServer(headers);
        await CaptureOnceAsync(store, server.Port, policy);

        return Assert.Single(await RecordsAsync(store));
    }

    private static async Task CaptureOnceAsync(
        InMemoryRunesvanerStore store,
        int port,
        RunesvanerHeaderPolicy? policy = null)
    {
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            "openai",
            "gpt-4o",
            "/chat/completions")))
        {
            using (RunesvanerRequestContext.Begin(request))
            {
                using var client = policy is null
                    ? new HttpClient(new RunesvanerHttpHandler())
                    : new HttpClient(new RunesvanerHttpHandler(RunesvanerHttpHandler.CreateSocketsHandler(), policy));

                using var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };

                using var response = await client.SendAsync(message, TestContext.Current.CancellationToken);
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            }

            request.Complete(new RunesvanerRequestResult(
                RequestStatus.Ok,
                5_000,
                null,
                ResponseModel: "gpt-4o-2026-08"));
        }
    }

    private static async Task<IReadOnlyList<RunesvanerRequestRecord>> RecordsAsync(IRunesvanerQueryStore store)
        => await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken);

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-ratelimit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Answers with the supplied quota headers, so each case controls exactly what the wire carries.</summary>
    private sealed class QuotaServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _server;
        private readonly string _headers;

        public QuotaServer(string headers)
        {
            _headers = headers;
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
                // A client that left mid-assertion is not a failure.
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

            const string Body = "{}";

            // Each non-empty line of the fixture becomes a response header.
            var extras = string.Concat(
                _headers
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Replace("\r", string.Empty, StringComparison.Ordinal) + "\r\n"));

            var response =
                $"HTTP/1.1 429 Too Many Requests\r\nContent-Type: application/json\r\n"
                + $"Content-Length: {Encoding.UTF8.GetByteCount(Body)}\r\n"
                + extras
                + "Connection: close\r\n\r\n"
                + Body;

            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
            await stream.FlushAsync();
        }
    }
}
