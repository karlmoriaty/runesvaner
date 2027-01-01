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
        // Each tool carries its own measured span, which is what the acceptance asks for ("a duration per
        // tool"). Only lower bounds are asserted, and deliberately no ordering between the two: the sleeps are
        // 30ms and 10ms, but a contended runner reschedules between them - a full-suite run measured 30.4ms then
        // 45.3ms and the ordering assertion failed on a scheduler, not on a bug. A captured duration is only a
        // claim that time was spent, not that one call beat another.
        Assert.True(
            tools[0].DurationUs >= 20_000,
            $"the first tool reported {tools[0].DurationUs} us for a call that slept 30 ms");
        Assert.True(
            tools[1].DurationUs >= 5_000,
            $"the second tool reported {tools[1].DurationUs} us for a call that slept 10 ms");

        // Ordering that IS guaranteed by construction: the second invocation started after the first.
        Assert.True(
            tools[1].StartOffsetUs >= tools[0].StartOffsetUs,
            $"tool offsets went backwards: {tools[0].StartOffsetUs} then {tools[1].StartOffsetUs}");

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
