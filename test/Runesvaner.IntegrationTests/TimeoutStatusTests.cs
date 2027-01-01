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
            new HttpClient { Timeout = TimeSpan.FromMilliseconds(150) },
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

    /// <summary>Accepts the connection and then says nothing, so the only way out is a deadline.</summary>
    private sealed class SilentServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<Task> _handlers = [];

        public SilentServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            for (var i = 0; i < 4; i++)
            {
                _handlers.Add(Task.Run(AcceptAsync));
            }
        }

        public int Port { get; }

        private async Task AcceptAsync()
        {
            try
            {
                while (await _listener.AcceptTcpClientAsync() is { } client)
                {
                    // Hold the connection open without responding: a client that stops is a timeout, a client
                    // that is refused gets a connection error and would test nothing here.
                    _ = client;
                    await Task.Delay(Timeout.Infinite);
                }
            }
            catch (Exception)
            {
                // Shutdown.
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();

            foreach (var handler in _handlers)
            {
                try
                {
                    await handler.WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (Exception)
                {
                    // The accept loop ends by cancellation at dispose.
                }
            }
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
