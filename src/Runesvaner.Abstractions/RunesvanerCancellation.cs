namespace Runesvaner;

/// <summary>
/// Tells an application cancellation apart from a timeout, which is how they reach the code today.
/// </summary>
/// <remarks>
/// docs/06-observability-model.md §8 says the two are separate and may coexist, and
/// docs/12-testing-and-benchmarks.md §8 requires a timeout to be recorded as a timeout with partial data kept.
/// What arrives instead is indistinguishable: <see cref="HttpClient"/> and the generated SDKs raise
/// <see cref="TaskCanceledException"/> when a request deadline expires as well as when the caller cancels, so
/// every integration reported both as <see cref="RequestStatus.Cancelled"/> and an operator reading a hung or
/// rate-limited provider was handed the opposite diagnosis - "the caller gave up" for a call the provider never
/// answered. The distinction therefore rests on two facts that can be observed here: whether the caller's token
/// was signalled, and what the exception carried inside it. Message text is not consulted, because a provider that
/// writes the word "timeout" into an error body would otherwise be recorded as a deadline the client never hit.
/// </remarks>
public static class RunesvanerCancellation
{
    /// <summary>
    /// Classifies an <see cref="OperationCanceledException"/> raised while a recorded request was in flight.
    /// </summary>
    /// <param name="exception">The exception the call threw.</param>
    /// <param name="cancellationToken">The token that was passed to that call.</param>
    /// <returns>The status the record should carry.</returns>
    public static RequestStatus Classify(
        OperationCanceledException exception,
        CancellationToken cancellationToken)
        => Classify(exception, cancellationToken.IsCancellationRequested);

    /// <summary>
    /// Classifies a cancellation from the two facts that decide it, for callers that already know whether the
    /// cancellation was requested and for tests that need to assert on a cancelled token as data rather than as
    /// plumbing.
    /// </summary>
    /// <param name="exception">The exception the call threw.</param>
    /// <param name="cancellationRequested">Whether the caller's own token had been signalled.</param>
    /// <returns>The status the record should carry.</returns>
    public static RequestStatus Classify(
        OperationCanceledException exception,
        bool cancellationRequested)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception.InnerException is HttpRequestException)
        {
            // A transport failure surfacing inside a cancellation is still a transport failure. Calling it
            // Cancelled would hide a connection reset, and calling it Timeout would blame a deadline that was
            // never reached.
            return RequestStatus.Error;
        }

        if (exception.InnerException is TimeoutException)
        {
            // Measured, not assumed: a real HttpClient timeout on this runtime is a TaskCanceledException whose
            // inner exception is TimeoutException, with the elapsed deadline named in the message.
            return RequestStatus.Timeout;
        }

        if (!cancellationRequested)
        {
            // Nothing the caller controls was signalled, yet the call stopped as a cancellation. What is left is
            // a deadline owned by a layer below - a client or gateway timeout - which is the case the operator
            // needs to see as a timeout rather than as their own cancel.
            return RequestStatus.Timeout;
        }

        return RequestStatus.Cancelled;
    }

    /// <summary>
    /// Reports whether a cancellation was a timeout, for the streaming fields that describe how a call ended.
    /// </summary>
    /// <param name="exception">The exception the stream threw.</param>
    /// <param name="cancellationToken">The token that was passed to that call.</param>
    /// <returns>True when the deadline, rather than the caller, ended the stream.</returns>
    public static bool IsTimeout(
        OperationCanceledException exception,
        CancellationToken cancellationToken)
        => Classify(exception, cancellationToken.IsCancellationRequested) == RequestStatus.Timeout;
}
