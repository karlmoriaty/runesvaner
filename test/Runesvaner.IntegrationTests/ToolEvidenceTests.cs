using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Covers the tool evidence a chat decorator can prove from the options it was handed and the content the
/// response carried: what was offered, what the model asked for, and which result came back failed
/// (issue #13 - without it, a tool-calling agent records as one anonymous chat call).
/// </summary>
public sealed class ToolEvidenceTests
{
    [Fact]
    public async Task OfferedToolsAndModeAreRecorded()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StubChatClient(),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status please") },
            new ChatOptions
            {
                Tools = [new StubTool("lookup_order"), new StubTool("send_email")],
                ToolMode = ChatToolMode.Auto,
                AllowMultipleToolCalls = true,
                ResponseFormat = ChatResponseFormat.Json,
                ConversationId = "conv-77",
            },
            TestContext.Current.CancellationToken);

        var tags = Assert.Single(store.Records).Tags!;

        Assert.Equal("2", tags["tool.available.count"]);
        Assert.Equal("lookup_order,send_email", tags["tool.available.names"]);
        Assert.Equal("auto", tags["tool.mode"]);
        Assert.Equal("allowed", tags["tool.multiple"]);
        Assert.Equal("json", tags["response.format"]);

        // A provider-side conversation is correlation data rather than prompt content, and it is what explains
        // a multi-turn request's input-token growth.
        Assert.Equal("conv-77", tags["conversation.id"]);
    }

    [Fact]
    public async Task RequestedToolCallsAreRecordedWithoutResultPayloads()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StubChatClient(new StubTool("lookup_order")),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions { Tools = [new StubTool("lookup_order")] },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(store.Records);
        var tags = record.Tags!;

        Assert.Equal("1", tags["tool.requested.count"]);
        Assert.Equal("lookup_order", tags["tool.requested.names"]);
        Assert.Equal("1", tags["tool.result.count"]);
        Assert.False(tags.ContainsKey("tool.failed.count"));

        // Recording that a tool ran must not smuggle its payload in: no content was captured.
        Assert.Null(record.Content);
    }

    [Fact]
    public async Task FailedToolResultIsCountedButNotDescribed()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StubChatClient(new StubTool("send_email"), fail: true),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "notify the customer") },
            new ChatOptions { Tools = [new StubTool("send_email")] },
            TestContext.Current.CancellationToken);

        var tags = Assert.Single(store.Records).Tags!;

        Assert.Equal("1", tags["tool.failed.count"]);
        Assert.Equal("1", tags["tool.result.count"]);

        // The exception text is application data, so only the count crosses the boundary.
        Assert.DoesNotContain(tags.Keys, key => key.Contains("messages", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StreamingRecordsToolEvidenceToo()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StubChatClient(new StubTool("lookup_order")),
            recorder,
            ContentCaptureMode.None);

        await foreach (var update in client.GetStreamingResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions { Tools = [new StubTool("lookup_order"), new StubTool("send_email")] },
            TestContext.Current.CancellationToken))
        {
            Assert.NotNull(update);
        }

        var tags = Assert.Single(store.Records).Tags!;

        Assert.Equal("1", tags["tool.requested.count"]);
        Assert.Equal("lookup_order", tags["tool.requested.names"]);
        Assert.Equal("2", tags["tool.available.count"]);
    }

    [Fact]
    public async Task PlainCompletionCarriesNoToolTags()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StubChatClient(),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "hi") },
            new ChatOptions(),
            TestContext.Current.CancellationToken);

        var tags = Assert.Single(store.Records).Tags;

        Assert.False(tags?.ContainsKey("tool.requested.names") ?? false);
        Assert.False(tags?.ContainsKey("tool.available.names") ?? false);
    }

    [Fact]
    public async Task InformationalToolContentIsNotCounted()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });
        using var client = new RunesvanerChatClient(
            new StubChatClient(new StubTool("lookup_order"), informationalOnly: true),
            recorder,
            ContentCaptureMode.None);

        await client.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "order status") },
            new ChatOptions { Tools = [new StubTool("lookup_order")] },
            TestContext.Current.CancellationToken);

        var tags = Assert.Single(store.Records).Tags!;

        // The provider echoed it for context; the application was never asked to run it.
        Assert.False(tags.ContainsKey("tool.requested.names"));
        Assert.Equal("1", tags["tool.available.count"]);
    }

    private sealed class StubTool(string name) : AITool
    {
        public override string Name { get; } = name;

        public override string Description { get; } = "stub tool";
    }

    /// <summary>Returns a tool call plus its result, so the decorator sees a full round trip.</summary>
    private sealed class StubChatClient(
        StubTool? tool = null,
        bool fail = false,
        bool informationalOnly = false) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(Message()));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, Contents());
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private ChatMessage Message()
        {
            var contents = Contents();

            return contents.Count > 0
                ? new ChatMessage(ChatRole.Assistant, contents)
                : new ChatMessage(ChatRole.Assistant, "ok");
        }

        private List<AIContent> Contents()
        {
            if (tool is null)
            {
                return [new TextContent("ok")];
            }

            var call = new FunctionCallContent("call-1", tool.Name, new Dictionary<string, object?>())
            {
                InformationalOnly = informationalOnly,
            };

            var result = new FunctionResultContent("call-1", "the order shipped")
            {
                Exception = fail ? new InvalidOperationException("provider rejected the call") : null,
            };

            return [call, result];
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
