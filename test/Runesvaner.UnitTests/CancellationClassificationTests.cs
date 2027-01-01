using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers telling a caller's cancel apart from a deadline. Both arrive as the same exception type, and the two
/// diagnoses point at opposite problems: one means the application gave up, the other means the provider never
/// answered (docs/06-observability-model.md §8, docs/12-testing-and-benchmarks.md §8).
/// </summary>
public sealed class CancellationClassificationTests
{
    [Fact]
    public void AStoppedTokenIsACancel()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        var status = RunesvanerCancellation.Classify(
            new OperationCanceledException(source.Token),
            cancellationRequested: true);

        Assert.Equal(RequestStatus.Cancelled, status);
    }

    [Fact]
    public void ATimeoutWrappedInsideTheCancellationIsATimeout()
    {
        // What a real HttpClient deadline produces (measured): TaskCanceledException whose inner exception is
        // TimeoutException.
        using var source = new CancellationTokenSource();

        var exception = new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 0.15 seconds elapsing.",
            new TimeoutException("the deadline"));

        var status = RunesvanerCancellation.Classify(exception, source.Token);

        Assert.Equal(RequestStatus.Timeout, status);
        Assert.True(RunesvanerCancellation.IsTimeout(exception, source.Token));
    }

    [Fact]
    public void ADeadlineSurvivesTheCallerChangingTheirMindAfterwards()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        var exception = new TaskCanceledException("timed out", new TimeoutException());

        // A caller who cancels after the deadline expired still hit the timeout first, and the record should say
        // what actually ended the call rather than the last thing that happened to the token.
        Assert.Equal(RequestStatus.Timeout, RunesvanerCancellation.Classify(exception, source.Token));
    }

    [Fact]
    public void ACancellationNobodyRequestedIsATimeout()
    {
        using var source = new CancellationTokenSource();

        // A layer below reported a cancellation while the caller's token is untouched: a gateway or SDK deadline.
        // Recording this as Cancelled is the lie this class exists to stop.
        Assert.Equal(
            RequestStatus.Timeout,
            RunesvanerCancellation.Classify(new OperationCanceledException(), source.Token));
    }

    [Fact]
    public void ATransportFailureUnderneathIsNotACancellationAtAll()
    {
        using var source = new CancellationTokenSource();

        var exception = new OperationCanceledException(
            "aborted",
            new HttpRequestException("connection reset"));

        Assert.Equal(RequestStatus.Error, RunesvanerCancellation.Classify(exception, source.Token));
    }

    [Fact]
    public void StatusesNeverCollapseIntoEachOther()
    {
        using var cancelledSource = new CancellationTokenSource();
        cancelledSource.Cancel();

        var cancel = RunesvanerCancellation.Classify(
            new OperationCanceledException(cancelledSource.Token),
            cancelledSource.Token);

        using var idleSource = new CancellationTokenSource();
        var timeout = RunesvanerCancellation.Classify(
            new TaskCanceledException("x", new TimeoutException()),
            idleSource.Token);

        Assert.NotEqual(cancel, timeout);
    }

    [Fact]
    public void IsTimeoutAgreesWithClassify()
    {
        using var source = new CancellationTokenSource();

        var exception = new TaskCanceledException("x", new TimeoutException());

        Assert.Equal(
            RunesvanerCancellation.Classify(exception, source.Token) == RequestStatus.Timeout,
            RunesvanerCancellation.IsTimeout(exception, source.Token));
    }

    [Fact]
    public void ANullExceptionIsRejected()
    
    {
        Assert.Throws<ArgumentNullException>(
            () => RunesvanerCancellation.Classify(null!, cancellationRequested: false));
    }
}
