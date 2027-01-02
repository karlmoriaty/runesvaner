using Runesvaner;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// The acceptance shape from issue #13: an agent run with two tool round trips yields a parent record with
/// tool segments and a duration per tool, alongside the model calls it contained. Mirrors
/// samples/Runesvaner.Sample.Agent so CI checks the scenario the sample advertises.
/// </summary>
public sealed class AgentStepAcceptanceTests
{
    [Fact]
    public void TwoToolRoundTrips_ProduceAParentRecordWithPerToolSegments()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var turn = recorder.StartOperation(new RunesvanerRequestInfo(
            RunesvanerOperation.Agent,
            null,
            null,
            "agent.turn"));

        Assert.NotNull(turn);

        using (turn)
        {
            // Round trip one.
            using (var call = turn!.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Chat,
                "openai",
                "gpt-5",
                "/chat/completions")))
            {
                call.RecordUsage(new RunesvanerUsage(120, 18, null, null, UsageSource.Provider));
                call.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 30, null));
            }

            using (turn.StartTool("lookup_order"))
            {
                Thread.Sleep(30);
            }

            // Round trip two.
            using (var call = turn.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Chat,
                "openai",
                "gpt-5",
                "/chat/completions")))
            {
                call.RecordUsage(new RunesvanerUsage(160, 12, null, null, UsageSource.Provider));
                call.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 25, null));
            }

            using (turn.StartTool("send_email"))
            {
                Thread.Sleep(10);
            }
        }

        var parent = store.Records.Single(record => record.Operation == "Agent");
        var children = store.Records.Where(record => record.Operation == "Chat").ToArray();

        // The turn is one record, and the calls it contained are still theirs.
        Assert.Equal(2, children.Length);
        Assert.All(children, child => Assert.Equal(parent.RequestId, child.ParentRequestId));

        var tools = parent.Segments.Where(segment => segment.Kind == SegmentKind.Tool).ToArray();
        Assert.Equal(2, tools.Length);
        Assert.All(tools, segment => Assert.True(segment.DurationUs > 0));

        // A duration per tool, and the two are distinguishable: a single aggregate would have hidden which
        // call cost the turn its time. Sleep never returns early, so the lower bounds hold.
        Assert.True(
            tools[0].DurationUs >= 20_000 && tools[0].DurationUs > tools[1].DurationUs,
            $"expected per-tool durations to track the work, got {tools[0].DurationUs} then {tools[1].DurationUs}");
        Assert.True(tools[1].DurationUs >= 5_000);

        Assert.Equal("2", parent.Tags!["tool.count"]);
        Assert.Equal("lookup_order,send_email", parent.Tags["tool.names"]);
        Assert.True(parent.DurationUs >= tools.Sum(segment => segment.DurationUs));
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
