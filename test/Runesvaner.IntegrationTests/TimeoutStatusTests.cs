using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Proves the timeout/cancel distinction against a real <see cref="HttpClient"/> deadline, because a fake that
/// throws whatever the test wants proves nothing about which shape the framework actually produces
/// (docs/12-testing-and-benchmarks.md §8 requires the real client for timeout cases).
/// </summary>
public sealed class TimeoutStatusTests
{
    [Fact]
    public async Task ARealClientDeadlineIsRecordedAsTimeout()
    {
        await using var server = new SilentServer();

        var status = await RunAsync(
            new HttpClient { Timeout = TimeSpan.FromMilliseconds(750) },
 $"http://127.0.0.1:{server.Port}/",
            cancelCaller: false);

        Assert.Equal("Timeout", status);
    }

    [Fact]
    public async Task ACallersOwnCancelIsRecordedAsCancelled()
    {
        // Cancelled while genuinely in flight. An earlier version of this test connected to a closed port and
        // relied on HttpClient checking the token before the socket; on Windows that order differs and the call
        // fails as a connection error instead, so the cancellation is now produced the way an application
        // produces it - a wait that the caller stops.
        var status = await RunCancelAsync();

        Assert.Equal("Cancelled", status);
    }

    private static async Task<string> RunCancelAsync()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        using var client = new RunesvanerChatClient(
            new WaitingChatClient(),
            recorder,
            ContentCaptureMode.None);

        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hello") },
                new ChatOptions(),
                source.Token));

        return Assert.Single(store.Records).Status;
    }

    private static async Task<string> RunAsync(HttpClient inner, string url, bool cancelCaller)
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new HttpDependencyChatClient(inner, url),
            recorder,
            ContentCaptureMode.None);

        using var source = new CancellationTokenSource();

        if (cancelCaller)
        {
            source.Cancel();
        }

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hello") },
                new ChatOptions(),
                source.Token));

        // The exception must reach the caller unchanged: classification is a recording concern, not a behaviour
        // change, and a diagnostic tool that swallows or rewrites exceptions breaks the application above it.
        Assert.NotNull(thrown);

        Assert.False(store.Records.Count == 0, "the call was recorded nowhere");
        return Assert.Single(store.Records).Status;
    }

    /// <summary>Waits on the caller's token, which is what a cancelled application call looks like.</summary>
    private sealed class WaitingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "never reached"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>An IChatClient whose only work is a real HTTP call, so the deadline is the framework's.</summary>
    private sealed class HttpDependencyChatClient(HttpClient http, string url) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            using var response = await http.GetAsync(url, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, await response.Content.ReadAsStringAsync()));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => http.Dispose();
    }

    /// <summary>
    /// Accepts the connection, drains the request, and then never answers. Draining matters: the first version of
    /// this helper left the request bytes unread, and on Windows that produced a socket error before the client's
    /// own deadline, so the test failed on the shape of the connection rather than on the thing it means to
    /// measure. The loop also keeps accepting on its own task per connection, because the client's deadline is
    /// only interesting if the connection actually succeeded.
    /// </summary>
    private sealed class SilentServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _closing = new();
        private Task _acceptLoop;

        public SilentServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_closing.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_closing.Token);
                    _ = Task.Run(() => HoldAsync(client, _closing.Token));
                }
            }
            catch (Exception)
            {
                // Expected when the listener stops at dispose.
            }
        }

        private static async Task HoldAsync(TcpClient client, CancellationToken closing)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];

                    // Read what the client sent, so the connection is genuinely established and awaiting a
                    // response - that is the state a hung provider produces.
                    while (true)
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0)
                        {
                            return;
                        }

                        var text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                        if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            break;
                        }
                    }

                    // Stay silent past any reasonable client timeout.
                    await Task.Delay(TimeSpan.FromSeconds(30), closing);
                }
                catch (Exception)
                {
                    // The client hangs up when its deadline fires; that is the point of the test.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _closing.Cancel();
            _listener.Stop();

            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // The accept loop exits by cancellation.
            }

            _closing.Dispose();
        }
    }

    private sealed class CapturingStore : IRunesvanerStore
    {
        public List<RunesvanerRequestRecord> Records { get; } = [];

        public ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
