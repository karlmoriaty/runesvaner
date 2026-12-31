using System.Diagnostics;
using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;
using Runesvaner.Storage.Jsonl;

// Shows one step of an agent loop: the turn is recorded as its own request, the model calls stay separate
// records underneath it, and the tool bodies - which run here, between calls, where no transport observer can
// reach them - are timed explicitly. This is the shape issue #13 asks for: two tool round trips, a parent
// record carrying a tool segment per invocation.
var options = new RunesvanerOptions
{
    ApplicationName = "sample-agent",
    StorageMode = StorageMode.Jsonl,
    StoragePath = ".runesvaner",
};

var store = new JsonlRunesvanerStore(options.StoragePath);
var recorder = new RunesvanerRecorder(store, options);
using var client = new RunesvanerChatClient(new OrderAssistant(), recorder, ContentCaptureMode.Metadata);

var messages = new List<ChatMessage> { new(ChatRole.User, "Where is order 4711, then email the customer.") };

var turn = recorder.StartOperation(new RunesvanerRequestInfo(
    RunesvanerOperation.Agent,
    null,
    null,
    "agent.turn"))!;

// Round trip one: the model asks for a lookup.
var first = await client.GetResponseAsync(messages, ToolOptions(), CancellationToken.None);
foreach (var call in Calls(first))
{
    using (turn.StartTool(call.Name))
    {
        messages.Add(new ChatMessage(ChatRole.Assistant, [call]));
        messages.Add(new ChatMessage(ChatRole.Tool, [Result(call, Run(call))]));
    }
}

// Round trip two: it asks for the email, then answers.
var second = await client.GetResponseAsync(messages, ToolOptions(), CancellationToken.None);
foreach (var call in Calls(second))
{
    using (turn.StartTool(call.Name))
    {
        messages.Add(new ChatMessage(ChatRole.Assistant, [call]));
        messages.Add(new ChatMessage(ChatRole.Tool, [Result(call, Run(call))]));
    }
}

var answer = await client.GetResponseAsync(messages, ToolOptions(), CancellationToken.None);

Console.WriteLine(answer.Text);
Console.WriteLine($"Turn {turn.RequestId} recorded with its children linked to it.");

turn.Dispose();
await recorder.FlushAsync();

// The turn's own record shows where the step spent its time, without opening the children. Read back through
// the query store, because that is what Studio and the CLI do with the same capture.
// Typed as the interface: the filtered overload is a default interface member, so it is not reachable through
// the concrete class name - a third-party store sees the same rule.
IRunesvanerQueryStore queries = new JsonlRunesvanerQueryStore(options.StoragePath);
var all = await queries.ReadRequestsAsync(
    new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
    CancellationToken.None);
var record = all.Single(candidate => candidate.RequestId == turn.RequestId);

var segments = record.Segments.ToArray();
Console.WriteLine($"Turn duration {record.DurationUs / 1000} ms in {segments.Length} segments:");
foreach (var segment in segments)
{
    Console.WriteLine($"  {segment.Kind,-12} offset {segment.StartOffsetUs / 1000,6} ms  duration {segment.DurationUs / 1000,5} ms  lane {segment.Lane}");
}

foreach (var child in await queries.ReadRequestsAsync(
    new RunesvanerQueryFilter { ParentRequestId = turn.RequestId },
    CancellationToken.None))
{
    Console.WriteLine($"  child {child.Operation,-5} {child.Status,-8} {child.DurationUs / 1000,5} ms  {child.RequestId}");
}


Console.WriteLine($"Captured to {Path.GetFullPath(options.StoragePath)}");

static ChatOptions ToolOptions() => new()
{
    Tools = [new LookupOrder(), new SendEmail()],
    ToolMode = ChatToolMode.Auto,
};

static IEnumerable<FunctionCallContent> Calls(ChatResponse response)
    => response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>();

static FunctionResultContent Result(FunctionCallContent call, string payload)
    => new(call.CallId, payload);

static string Run(FunctionCallContent call)
{
    // Stand-in for the application's own work: a lookup and a send, each with its own latency.
    Thread.Sleep(call.Name == "lookup_order" ? 40 : 25);
    return call.Name == "lookup_order" ? "{\"status\":\"shipped\"}" : "{\"sent\":true}";
}

internal sealed class LookupOrder : AITool
{
    public override string Name { get; } = "lookup_order";

    public override string Description { get; } = "Look up an order by identifier";
}

internal sealed class SendEmail : AITool
{
    public override string Name { get; } = "send_email";

    public override string Description { get; } = "Email the customer";
}

/// <summary>Answers the scripted two-round-trip conversation the sample drives.</summary>
internal sealed class OrderAssistant : IChatClient
{
    private int callCount;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        callCount++;

        var contents = new List<AIContent> { new TextContent(string.Empty) };

        switch (callCount)
        {
            case 1:
                contents.Add(new FunctionCallContent("call-1", "lookup_order", new Dictionary<string, object?>()));
                break;
            case 2:
                contents.Add(new FunctionCallContent("call-2", "send_email", new Dictionary<string, object?>()));
                break;
            default:
                contents.Clear();
                contents.Add(new TextContent("Order 4711 shipped yesterday; the customer has been emailed."));
                break;
        }

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            Usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 18, TotalTokenCount = 138 },
        });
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
