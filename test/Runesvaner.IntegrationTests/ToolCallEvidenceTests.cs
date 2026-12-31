using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Covers the tool-call evidence a chat decorator can prove from the response alone: which tools the model
/// asked to run, on both the non-streaming and the streaming path
/// (docs/05-technical-design.md §9.2 lists tool calls as recorded work).
/// </summary>
public sealed class ToolCallEvidenceTests
{
    [Fact]
    public async Task GetResponseAsync_RecordsRequestedToolNames()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new ToolCallingChatClient(),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions(),
            TestContext.Current.CancellationToken);

        var record = Assert.Single(store.Records);

        Assert.Equal("2", record.Tags!["tool.requested.count"]);
        Assert.Equal("lookup_order,send_email", record.Tags["tool.requested.names"]);
    }

    [Fact]
    public async Task GetResponseAsync_RecordsRequestedToolEvenWithoutTextCapture()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new ToolCallingChatClient(single: true),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions(),
            TestContext.Current.CancellationToken);

        var record = Assert.Single(store.Records);

        Assert.Equal("1", record.Tags!["tool.requested.count"]);
        Assert.Equal("lookup_order", record.Tags["tool.requested.names"]);
        Assert.Null(record.Content);
    }

    [Fact]
    public async Task GetResponseAsync_OmitsToolTagsWhenNoToolsWereRequested()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new PlainChatClient(),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "hi") },
            new ChatOptions(),
            TestContext.Current.CancellationToken);

        var record = Assert.Single(store.Records);
        Assert.False(record.Tags?.ContainsKey("tool.requested.names") ?? false);
    }

    [Fact]
    public async Task Streaming_RecordsRequestedToolNames()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StreamingToolChatClient(),
            recorder,
            ContentCaptureMode.None);

        await foreach (var update in client.GetStreamingResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions(),
            TestContext.Current.CancellationToken))
        {
            Assert.NotNull(update);
        }

        var record = Assert.Single(store.Records);

        Assert.Equal("1", record.Tags!["tool.requested.count"]);
        Assert.Equal("lookup_order", record.Tags["tool.requested.names"]);
    }

    [Fact]
    public async Task Streaming_DoesNotCountInformationalToolContent()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StreamingToolChatClient(informationalOnly: true),
            recorder,
            ContentCaptureMode.None);

        await foreach (var _ in client.GetStreamingResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions(),
            TestContext.Current.CancellationToken))
        {
        }

        var record = Assert.Single(store.Records);
        Assert.False(record.Tags?.ContainsKey("tool.requested.names") ?? false);
    }

    private static FunctionCallContent Call(string name, bool informationalOnly = false)
        => new("call-" + name, name, new Dictionary<string, object?>())
        {
            InformationalOnly = informationalOnly,
        };

    private sealed class ToolCallingChatClient(bool single = false) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var contents = new List<AIContent> { new TextContent("working on it") };

            if (single)
            {
                contents.Add(Call("lookup_order"));
            }
            else
            {
                contents.Add(Call("lookup_order"));
                contents.Add(Call("send_email"));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)));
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

    private sealed class StreamingToolChatClient(bool informationalOnly = false) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, "here")
            {
                Contents = [Call("lookup_order", informationalOnly)],
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class PlainChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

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
