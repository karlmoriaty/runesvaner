using System.Diagnostics;
using System.Globalization;

namespace Runesvaner;

/// <summary>
/// Links the requests recorded inside one agent step to that step and mirrors their measured durations onto it
/// as segments, so the parent's waterfall and the children's records describe the same work
/// (docs/06-observability-model.md §11).
/// </summary>
public sealed class RunesvanerOperationTrace : IRunesvanerOperationTrace, IRunesvanerSegmentMirror
{
    private readonly IRunesvanerRecorder _recorder;
    private readonly IRunesvanerRequest _scope;
    private readonly long _startTimestamp;
    private readonly List<string> _toolNames = [];

    /// <summary>Occupied time intervals per lane, used to keep concurrent children off the same lane.</summary>
    private readonly List<List<(long Start, long End)>> _lanes = [];

    private IDisposable? _parentScope;
    private readonly object _gate = new();
    private bool _completed;

    private RunesvanerOperationTrace(IRunesvanerRecorder recorder, IRunesvanerRequest scope)
    {
        _recorder = recorder;
        _scope = scope;
        _startTimestamp = Stopwatch.GetTimestamp();
    }

    /// <inheritdoc />
    public string RequestId => _scope.RequestId;

    /// <summary>
    /// Opens the step: records it, publishes it as the ambient parent for the async flow, and hands back the
    /// trace. The parent scope carries this object, so durations mirror onto the step rather than only being
    /// linked.
    /// </summary>
    internal static RunesvanerOperationTrace Open(IRunesvanerRecorder recorder, IRunesvanerRequest scope)
    {
        var trace = new RunesvanerOperationTrace(recorder, scope);
        trace._parentScope = RunesvanerRequestContext.BeginParent(
            scope.RequestId,
            trace._startTimestamp,
            trace);
        return trace;
    }

    /// <inheritdoc />
    public IRunesvanerRequest StartChild(RunesvanerRequestInfo info)
    {
        var child = _recorder.StartRequest(info with { ParentRequestId = RequestId });
        var startOffsetUs = DeltaMicroseconds(Stopwatch.GetTimestamp());

        // Two scopes, in this order. The child becomes the parent of anything nested further inside it, and it
        // becomes the ambient request so an adapter records the call once instead of starting a duplicate
        // record of the same call. The pushed parent carries no mirror on purpose, so work deeper inside the
        // child mirrors onto the child rather than passing straight through to this step.
        return new ChildScope(
            this,
            child,
            info.Operation,
            startOffsetUs,
            new CompositeScope(
                RunesvanerRequestContext.BeginParent(child.RequestId),
                RunesvanerRequestContext.Begin(child)));
    }

    /// <inheritdoc />
    public IDisposable StartTool(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        return new ToolStep(this, toolName, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Completes the step record, which already carries every segment its children and tools contributed. The
    /// step itself is recorded as successful; a child that failed is visible in its own record, and the step's
    /// duration covers the whole turn including that failure.
    /// </summary>
    public void Dispose()
    {
        string[] tools;

        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            tools = [.. _toolNames];
        }

        // Close the parent scope first: otherwise the step sits inside its own parent scope when its record is
        // built, and it ends up linked to and mirrored onto itself.
        _parentScope?.Dispose();

        if (tools.Length > 0)
        {
            // Tagged on the step rather than recorded as separate requests, so an agent turn that called three
            // tools does not invent API requests that were never made.
            _scope.RecordTagIfSupported("tool.count", tools.Length.ToString(CultureInfo.InvariantCulture));
            _scope.RecordTagIfSupported("tool.names", string.Join(',', tools));
        }

        _scope.Complete(new RunesvanerRequestResult(
            RequestStatus.Ok,
            Stopwatch.GetElapsedTime(_startTimestamp).Ticks / 10,
            null));
        _scope.Dispose();
    }

    /// <inheritdoc />
    void IRunesvanerSegmentMirror.Mirror(RunesvanerOperation operation, long startOffsetUs, long durationUs)
        => Record(SegmentFor(operation), startOffsetUs, durationUs);

    /// <summary>
    /// Adds a segment to the step, allocating a lane so work that ran at the same time is not drawn as if it ran
    /// one after another (docs/06-observability-model.md §5.2: parallel segments use lanes and their durations
    /// must not simply be summed).
    /// </summary>
    private void Record(SegmentKind kind, long startOffsetUs, long durationUs)
    {
        var start = Math.Max(0, startOffsetUs);
        var length = Math.Max(1, durationUs);
        var end = start + length;
        int lane;

        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            lane = 0;
            while (lane < _lanes.Count && _lanes[lane].Any(interval => interval.Start < end && start < interval.End))
            {
                lane++;
            }

            if (lane == _lanes.Count)
            {
                _lanes.Add([]);
            }

            _lanes[lane].Add((start, end));
        }

        _scope.RecordSegment(new RunesvanerSegment(
            kind,
            start,
            length,
            false,
            SegmentMeasurement.Stopwatch,
            lane));
    }

    private void RecordTool(string toolName, long startedTimestamp)
    {
        // A tool that threw still consumed the time it took, so the duration is recorded either way; the failure
        // status belongs to the tool's own record, when the application opens one.
        Record(SegmentKind.Tool, DeltaMicroseconds(startedTimestamp), WallMicrosecondsSince(startedTimestamp));

        lock (_gate)
        {
            if (!_completed)
            {
                _toolNames.Add(toolName);
            }
        }
    }

    private long WallMicrosecondsSince(long startedTimestamp)
        => Math.Max(1, Stopwatch.GetElapsedTime(startedTimestamp).Ticks / 10);

    private long DeltaMicroseconds(long fromTimestamp)
    {
        var delta = fromTimestamp - _startTimestamp;
        return delta <= 0 ? 0 : delta * 1_000_000 / Stopwatch.Frequency;
    }

    private static SegmentKind SegmentFor(RunesvanerOperation operation) => operation switch
    {
        RunesvanerOperation.VectorSearch => SegmentKind.VectorSearch,
        RunesvanerOperation.Rerank => SegmentKind.Rerank,
        RunesvanerOperation.Embeddings => SegmentKind.Embedding,
        RunesvanerOperation.Tool => SegmentKind.Tool,
        _ => SegmentKind.Generation,
    };

    /// <summary>A child record opened inside a step: a normal request scope plus the scopes it publishes.</summary>
    private sealed class ChildScope(
        RunesvanerOperationTrace trace,
        IRunesvanerRequest child,
        RunesvanerOperation operation,
        long startOffsetUs,
        IDisposable scopes) : IRunesvanerRequest
    {
        public string RequestId => child.RequestId;

        public void RecordSegment(RunesvanerSegment segment) => child.RecordSegment(segment);

        public void RecordUsage(RunesvanerUsage usage) => child.RecordUsage(usage);

        public void RecordContent(RunesvanerContentCapture content) => child.RecordContent(content);

        public void Complete(RunesvanerRequestResult result)
        {
            child.Complete(result);
            trace.Record(SegmentFor(operation), startOffsetUs, result.DurationUs);
        }

        public void Dispose()
        {
            child.Dispose();
            scopes.Dispose();
        }
    }

    /// <summary>Disposes async-local scopes in the reverse order they were opened.</summary>
    private sealed class CompositeScope(IDisposable outer, IDisposable inner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            inner.Dispose();
            outer.Dispose();
        }
    }

    /// <summary>One timed tool invocation.</summary>
    private sealed class ToolStep(RunesvanerOperationTrace trace, string toolName, long startedTimestamp)
        : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            trace.RecordTool(toolName, startedTimestamp);
        }
    }
}
