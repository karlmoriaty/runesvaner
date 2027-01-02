namespace Runesvaner;

/// <summary>Creates request scopes and decides whether collection is active.</summary>
public interface IRunesvanerRecorder
{
    /// <summary>Gets whether collection is enabled.</summary>
    bool IsEnabled { get; }

    /// <summary>Starts a request scope, or a no-op scope when sampling drops it.</summary>
    IRunesvanerRequest StartRequest(RunesvanerRequestInfo info);

    /// <summary>Flushes pending records to the underlying store.</summary>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts an agent-step trace: a parent record whose children remain separate, linked records.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="StartRequest"/>, the returned object is a container: calls it opens are recorded as
    /// their own records with <see cref="RunesvanerRequestInfo.ParentRequestId"/> set, which is what an agent
    /// loop needs - an inline scope folds its children away, so a slow tool inside a turn is invisible.
    /// Implementations that cannot separate a step from a call return null, and callers fall back to
    /// <see cref="StartRequest"/>.
    /// </remarks>
    IRunesvanerOperationTrace? StartOperation(RunesvanerRequestInfo info) => null;
}

/// <summary>A single in-flight request being recorded.</summary>
public interface IRunesvanerRequest : IDisposable
{
    /// <summary>Gets the request identifier.</summary>
    string RequestId { get; }

    /// <summary>Adds a latency segment to the request.</summary>
    void RecordSegment(RunesvanerSegment segment);

    /// <summary>Sets the token usage for the request.</summary>
    void RecordUsage(RunesvanerUsage usage);

    /// <summary>Sets captured prompt or response content according to the capture mode.</summary>
    void RecordContent(RunesvanerContentCapture content);

    /// <summary>Completes the request and persists it.</summary>
    void Complete(RunesvanerRequestResult result);
}

/// <summary>Writes completed request records to a storage backend.</summary>
public interface IRunesvanerStore
{
    /// <summary>Writes one request record.</summary>
    ValueTask WriteAsync(RunesvanerRequestRecord record, CancellationToken cancellationToken = default);

    /// <summary>Flushes pending writes.</summary>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);
}
/// <summary>
/// Optional sink for evidence an integration learns after a scope opened, such as transport retries and
/// provider response identifiers. Implementations that do not support it simply do not implement it, so the
/// recorder interfaces keep their shape for third-party stores and instrumentation bridges.
/// </summary>
public interface IRunesvanerEvidenceSink
{
    /// <summary>
    /// Records that a previous transport attempt failed with <paramref name="statusCode"/> and the caller
    /// retried inside the same request.
    /// </summary>
    /// <param name="statusCode">HTTP status of the failed attempt.</param>
    /// <param name="retryAfter">Delay the provider asked for, when it sent a Retry-After header.</param>
    /// <param name="waited">Time actually spent between the failed attempt and the retry.</param>
    /// <param name="failedAtOffsetUs">Offset of the failed attempt from the start of the request, in microseconds.</param>
    /// <param name="mayBeBilled">
    /// Whether the failed attempt has to be treated as possibly billed. A rate limit rejection is not billed;
    /// a server error or a timeout after the model may have run is.
    /// </param>
    void RecordRetry(
        int statusCode,
        TimeSpan? retryAfter,
        TimeSpan waited,
        long failedAtOffsetUs,
        bool mayBeBilled);

    /// <summary>
    /// Records the quota evidence a provider returned with this response.
    /// </summary>
    /// <param name="rateLimit">
    /// The parsed fields. Implementations that store what they are given should keep this out of metric
    /// dimensions: a per-tier quota reading belongs on the record and the span, next to the identity of the call
    /// that received it.
    /// </param>
    /// <remarks>
    /// Default-implemented as a no-op, so a third-party evidence sink written before this member existed keeps
    /// compiling and simply does not collect quota evidence.
    /// </remarks>
    void RecordRateLimit(RunesvanerRateLimit rateLimit)
    {
    }

    /// <summary>Records a low-cardinality tag learned from the transport or the provider response.</summary>
    /// <param name="key">Tag name.</param>
    /// <param name="value">Tag value.</param>
    void RecordTag(string key, string value);
}
