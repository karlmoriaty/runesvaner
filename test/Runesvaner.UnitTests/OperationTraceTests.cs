using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers agent-step operation traces: children stay separate records linked to the step, their durations are
/// mirrored onto the step as segments, tool invocations inside the step are timed, and the ambient scope an
/// adapter sees is the child rather than a duplicate record of it
/// (docs/06-observability-model.md §11, docs/05-technical-design.md §9.2).
/// </summary>
public sealed class OperationTraceTests
{
    [Fact]
    public void StartChild_LinksRecordAndMirrorsSegment()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "agent.turn");
        string childId;

        using (trace)
        {
            using (var child = trace.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Chat,
                "openai",
                "gpt-5",
                "/chat/completions")))
            {
                childId = child.RequestId;
                child.RecordUsage(new RunesvanerUsage(10, 5, null, null, UsageSource.Provider));
                child.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 5_000, 1_000));
            }
        }

        Assert.Equal(2, store.Records.Count);

        var step = Record(store, trace.RequestId);
        var childRecord = Record(store, childId);

        Assert.Equal(step.RequestId, childRecord.ParentRequestId);
        Assert.Null(step.ParentRequestId);
        Assert.Equal(trace.RequestId, step.RequestId);

        var mirrored = Segment(step, SegmentKind.Generation);
        Assert.Equal(5_000L, mirrored.DurationUs);
        Assert.Equal(SegmentMeasurement.Stopwatch, mirrored.Measurement);
        Assert.False(mirrored.Estimated);
        Assert.Equal(5_000L, childRecord.DurationUs);
        Assert.True(step.DurationUs >= 1L);
    }

    [Fact]
    public void UnwrappedCalls_StillInheritTheStep()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "agent.turn");

        using (trace)
        {
            // No adapter wrapped this call: it is recorded on its own, yet it happened inside the step, so the
            // link comes from the ambient parent rather than something the caller had to remember to pass.
            using (var call = recorder.StartRequest(new RunesvanerRequestInfo(
                RunesvanerOperation.VectorSearch,
                "qdrant",
                null,
                "/collections/search")))
            {
                call.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 900, null));
            }
        }

        var step = Record(store, trace.RequestId);
        var retrieval = store.Records.Single(record => record.Operation == "VectorSearch");

        Assert.Equal(step.RequestId, retrieval.ParentRequestId);
        Assert.Equal(900L, Segment(step, SegmentKind.VectorSearch).DurationUs);
    }

    [Fact]
    public void StartChild_PublishesAmbientRequestAndLinksExplicitChildren()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "agent.turn");
        string childId;

        using (trace)
        {
            using (var child = trace.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Chat,
                "openai",
                "gpt-5",
                null)))
            {
                childId = child.RequestId;

                // Adapters check for an ambient request before starting one of their own, so the call this child
                // stands for is recorded once instead of twice.
                Assert.True(RunesvanerRequestContext.IsActive);
                Assert.Equal(child.RequestId, RunesvanerRequestContext.Request!.RequestId);
                Assert.Equal(child.RequestId, RunesvanerRequestContext.ActiveParentRequestId);

                using (var nested = recorder.StartRequest(new RunesvanerRequestInfo(
                    RunesvanerOperation.Chat,
                    "openai",
                    "gpt-5",
                    null)))
                {
                    nested.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 300, null));
                }

                child.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 700, null));
            }

            var childRecord = Record(store, childId);
            var nestedRecord = store.Records.Single(record => record.DurationUs == 300);

            // The step is only written when it completes, so it is not in the store yet.
            Assert.Equal(2, store.Records.Count);
            Assert.Equal(trace.RequestId, childRecord.ParentRequestId);
            Assert.Equal(childId, nestedRecord.ParentRequestId);
            Assert.Empty(childRecord.Segments);
        }

        var step = Record(store, trace.RequestId);

        Assert.Equal(3, store.Records.Count);
        Assert.Equal(700L, Segment(step, SegmentKind.Generation).DurationUs);
        // Leaving the step clears both scopes, so a later request is not attached to a finished turn.
        Assert.Null(RunesvanerRequestContext.ActiveParentRequestId);
        Assert.False(RunesvanerRequestContext.IsActive);
    }

    [Fact]
    public void StartTool_TimesTheInvocationAndNamesItOnTheStep()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "agent.turn");

        using (trace)
        {
            using (trace.StartTool("lookup_order"))
            {
                Thread.SpinWait(200_000);
            }

            using (trace.StartTool("send_email"))
            {
                Thread.SpinWait(200_000);
            }
        }

        var step = Record(store, trace.RequestId);
        var tools = step.Segments.Where(segment => segment.Kind == SegmentKind.Tool).ToArray();

        Assert.Equal(2, tools.Length);
        Assert.All(tools, segment =>
        {
            Assert.True(segment.DurationUs > 0, "a stopwatch-measured tool step cannot report zero time");
            Assert.False(segment.Estimated);
            Assert.Equal(SegmentMeasurement.Stopwatch, segment.Measurement);
        });

        // Offsets are relative to the step and keep the order the tools ran in.
        Assert.True(tools[0].StartOffsetUs <= tools[1].StartOffsetUs);

        // The tools ran one after another, so they belong on the same lane (docs/06-observability-model.md §5.2
        // reserves extra lanes for work that actually overlapped).
        Assert.Equal(0, tools[0].Lane);
        Assert.Equal(0, tools[1].Lane);
        Assert.True(tools[1].StartOffsetUs >= tools[0].DurationUs);

        Assert.Equal("2", step.Tags!["tool.count"]);
        Assert.Equal("lookup_order,send_email", step.Tags["tool.names"]);
    }

    [Fact]
    public void RerankChild_BecomesARerankSegment()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "rag.answer", RunesvanerOperation.Rag);

        using (trace)
        {
            using var rerank = trace.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Rerank,
                "cohere",
                "rerank-english-v3",
                "/rerank"));

            rerank.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 1_200, null));
        }

        var step = Record(store, trace.RequestId);

        Assert.Equal(1_200L, Segment(step, SegmentKind.Rerank).DurationUs);
        Assert.Equal(1_200L, store.Records.Single(record => record.Operation == "Rerank").DurationUs);
    }

    [Fact]
    public void NestedSteps_MirrorOneLevelOnly()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var outer = StartOperation(recorder, "agent.turn");
        string innerId;

        using (outer)
        {
            var inner = StartOperation(recorder, "subagent.turn");
            innerId = inner.RequestId;

            using (inner)
            {
                using var call = inner.StartChild(new RunesvanerRequestInfo(
                    RunesvanerOperation.Chat,
                    "openai",
                    "gpt-5",
                    null));

                call.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 200, null));
            }

            var callRecord = store.Records.Single(record => record.Operation == "Chat");

            Assert.Equal(innerId, callRecord.ParentRequestId);
            Assert.Equal(200L, Segment(Record(store, innerId), SegmentKind.Generation).DurationUs);
        }

        var steps = store.Records.Where(record => record.Operation == "Agent").ToArray();
        Assert.Equal(2, steps.Length);

        var outerRecord = steps.Single(record => record.ParentRequestId is null);
        var innerRecord = steps.Single(record => record.RequestId == innerId);

        Assert.Equal(outer.RequestId, outerRecord.RequestId);
        Assert.Equal(innerId, innerRecord.RequestId);
        Assert.Equal(outer.RequestId, innerRecord.ParentRequestId);

        // The chat call mirrored onto the subagent step, and the subagent step mirrored onto the outer turn -
        // never both, which is what makes a step's residual time mean something.
        Assert.Equal(SegmentKind.Generation, Segment(innerRecord, SegmentKind.Generation).Kind);
        Assert.Single(outerRecord.Segments, segment => segment.Kind == SegmentKind.Generation);
    }

    [Fact]
    public void ConcurrentChildren_DoNotShareALane()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "agent.turn");

        using (trace)
        {
            // Both children are opened before either completes and each outlasts the gap between their starts,
            // so the mirrored intervals overlap by construction.
            var first = trace.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Chat, "openai", "gpt-5", null));
            var second = trace.StartChild(new RunesvanerRequestInfo(
                RunesvanerOperation.Chat, "openai", "gpt-5", null));

            first.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 5_000, null));
            second.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 5_000, null));
            first.Dispose();
            second.Dispose();
        }

        var step = Record(store, trace.RequestId);
        var generations = step.Segments
            .Where(segment => segment.Kind == SegmentKind.Generation)
            .ToArray();

        Assert.Equal(2, generations.Length);

        // Summing two lanes of the same wall-clock window as if they were sequential would inflate the step,
        // which is the error docs/06-observability-model.md §5.2 warns about.
        var overlaps = generations[0].StartOffsetUs <
            generations[1].StartOffsetUs + generations[1].DurationUs &&
            generations[1].StartOffsetUs < generations[0].StartOffsetUs + generations[0].DurationUs;

        Assert.True(overlaps);
        Assert.NotEqual(generations[0].Lane, generations[1].Lane);
    }

    [Fact]
    public void DisabledRecorder_DoesNotOpenATraceOrLeaveAParent()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = false });

        var trace = recorder.StartOperation(new RunesvanerRequestInfo(
            RunesvanerOperation.Agent,
            null,
            null,
            "agent.turn"));

        // A step that was never recorded cannot adopt children: they would point at a missing parent.
        Assert.Null(trace);
        Assert.Null(RunesvanerRequestContext.ActiveParentRequestId);
        Assert.Empty(store.Records);
    }

    [Fact]
    public void ZeroSampling_DoesNotOpenATrace()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            Enabled = true,
            SamplingRate = 0,
        });

        Assert.Null(recorder.StartOperation(new RunesvanerRequestInfo(
            RunesvanerOperation.Agent,
            null,
            null,
            "agent.turn")));

        Assert.Null(RunesvanerRequestContext.ActiveParentRequestId);
    }

    [Fact]
    public void Dispose_RestoresThePreviousParent()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        Assert.Null(RunesvanerRequestContext.ActiveParentRequestId);

        var trace = StartOperation(recorder, "agent.turn");
        Assert.Equal(trace.RequestId, RunesvanerRequestContext.ActiveParentRequestId);

        trace.Dispose();

        Assert.Null(RunesvanerRequestContext.ActiveParentRequestId);
        Assert.False(RunesvanerRequestContext.IsActive);

        // A step is never its own parent, even though its record is written while it is being closed.
        var step = Record(store, trace.RequestId);
        Assert.Null(step.ParentRequestId);

        using (var later = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            "openai",
            "gpt-5",
            null)))
        {
            later.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 100, null));
        }

        Assert.Null(store.Records.Single(record => record.Operation == "Chat").ParentRequestId);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var store = new CapturingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        var trace = StartOperation(recorder, "agent.turn");

        trace.Dispose();
        trace.Dispose();

        Assert.Single(store.Records);
        Assert.Null(RunesvanerRequestContext.ActiveParentRequestId);
    }

    private static IRunesvanerOperationTrace StartOperation(
        IRunesvanerRecorder recorder,
        string endpoint,
        RunesvanerOperation operation = RunesvanerOperation.Agent)
        => recorder.StartOperation(new RunesvanerRequestInfo(operation, null, null, endpoint))
            ?? throw new InvalidOperationException("the recorder must support operation traces");

    private static RunesvanerRequestRecord Record(CapturingStore records, string requestId)
        => records.Records.Single(record => record.RequestId == requestId);

    private static RunesvanerSegment Segment(RunesvanerRequestRecord record, SegmentKind kind)
        => record.Segments.Single(segment => segment.Kind == kind);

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

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
