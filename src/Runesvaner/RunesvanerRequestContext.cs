using System.Diagnostics;

namespace Runesvaner;

/// <summary>
/// Receives the duration of a request that finished inside an open agent step, so the step's waterfall shows
/// where the step spent its time. Implemented by <see cref="RunesvanerOperationTrace"/>.
/// </summary>
internal interface IRunesvanerSegmentMirror
{
    /// <summary>Mirrors a completed child request onto the step.</summary>
    /// <param name="operation">The child's operation, translated to a segment kind.</param>
    /// <param name="startOffsetUs">The child's start, relative to the step.</param>
    /// <param name="durationUs">The child's measured duration.</param>
    void Mirror(RunesvanerOperation operation, long startOffsetUs, long durationUs);
}

/// <summary>Async-local correlation between a recorder request and HTTP callbacks.</summary>
public static class RunesvanerRequestContext
{
    private static readonly AsyncLocal<Context?> Current = new();
    private static readonly AsyncLocal<ParentInfo?> Parent = new();

    /// <summary>Gets the active recorder request, or null outside a request scope.</summary>
    public static IRunesvanerRequest? Request => Current.Value?.Request;

    /// <summary>
    /// Gets the agent step the current async flow belongs to, when one is open. A recorder request started
    /// without an explicit parent inherits it, so calls made inside a step are linked even where no adapter
    /// wraps them, and their durations are mirrored onto the step.
    /// </summary>
    public static string? ActiveParentRequestId => Parent.Value?.RequestId;

    /// <summary>Gets whether a request scope is active, which is how adapters avoid a duplicate record.</summary>
    public static bool IsActive => Current.Value is not null;

    /// <summary>Begins a request scope and returns a disposable that restores the previous scope.</summary>
    public static IDisposable Begin(IRunesvanerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var previous = Current.Value;
        Current.Value = new Context(request, Stopwatch.GetTimestamp());
        return new Scope(previous);
    }

    /// <summary>
    /// Begins a parent scope: requests started inside it are linked to <paramref name="requestId"/>. Only the
    /// link is provided, so a caller that has a parent identifier but no trace to mirror durations to can still
    /// keep the tree intact.
    /// </summary>
    /// <param name="requestId">The identifier child requests are linked to.</param>
    /// <returns>A disposable that ends the parent scope.</returns>
    public static IDisposable BeginParent(string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);

        return Push(new ParentInfo(requestId, Stopwatch.GetTimestamp(), null));
    }

    /// <summary>Converts an absolute stopwatch timestamp into microseconds relative to the request start.</summary>
    public static long ElapsedMicroseconds(long timestamp)
    {
        var context = Current.Value;
        if (context is null)
        {
            return 0;
        }

        return DeltaMicroseconds(context.StartedTimestamp, timestamp);
    }

    /// <summary>Returns the current time in microseconds relative to the request start.</summary>
    public static long NowMicroseconds()
        => ElapsedMicroseconds(Stopwatch.GetTimestamp());

    /// <summary>Records the stopwatch timestamp at which TCP connection establishment completed.</summary>
    public static void SetTcpCompleted(long timestamp)
    {
        if (Current.Value is { } context)
        {
            context.TcpCompletedTimestamp = timestamp;
        }
    }

    /// <summary>Gets the TCP completion timestamp for the active request, when one was recorded.</summary>
    public static bool TryGetTcpCompleted(out long timestamp)
    {
        if (Current.Value?.TcpCompletedTimestamp is { } value)
        {
            timestamp = value;
            return true;
        }

        timestamp = 0;
        return false;
    }

    /// <summary>
    /// Begins the parent scope of an open agent step, which additionally mirrors child durations onto it.
    /// </summary>
    internal static IDisposable BeginParent(string requestId, long startedTimestamp, IRunesvanerSegmentMirror mirror)
        => Push(new ParentInfo(requestId, startedTimestamp, mirror));

    /// <summary>
    /// Mirrors a completed request onto the step it belongs to, when that step is still open. Called by the
    /// recorder exactly once per record, so no scope implementation has to remember to report upwards.
    /// </summary>
    internal static void MirrorToActiveParent(
        RunesvanerOperation operation,
        long requestStartTimestamp,
        long durationUs)
    {
        if (Parent.Value is not { } parent || parent.Mirror is not { } mirror)
        {
            return;
        }

        mirror.Mirror(
            operation,
            Math.Max(0, DeltaMicroseconds(parent.StartedTimestamp, requestStartTimestamp)),
            Math.Max(1, durationUs));
    }

    private static IDisposable Push(ParentInfo info)
    {
        var previous = Parent.Value;
        Parent.Value = info;
        return new ParentScope(previous);
    }

    private static long DeltaMicroseconds(long fromTimestamp, long toTimestamp)
    {
        var delta = toTimestamp - fromTimestamp;
        return delta <= 0 ? 0 : delta * 1_000_000 / Stopwatch.Frequency;
    }

    private sealed class ParentInfo(string requestId, long startedTimestamp, IRunesvanerSegmentMirror? mirror)
    {
        public string RequestId { get; } = requestId;

        public long StartedTimestamp { get; } = startedTimestamp;

        public IRunesvanerSegmentMirror? Mirror { get; } = mirror;
    }

    private sealed class Context
    {
        public Context(IRunesvanerRequest request, long startedTimestamp)
        {
            Request = request;
            StartedTimestamp = startedTimestamp;
        }

        public IRunesvanerRequest Request { get; }

        public long StartedTimestamp { get; }

        public long? TcpCompletedTimestamp { get; set; }
    }

    private sealed class ParentScope : IDisposable
    {
        private readonly ParentInfo? _previous;
        private bool _disposed;

        public ParentScope(ParentInfo? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Parent.Value = _previous;
        }
    }

    private sealed class Scope : IDisposable
    {
        private readonly Context? _previous;
        private bool _disposed;

        public Scope(Context? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Current.Value = _previous;
        }
    }
}
