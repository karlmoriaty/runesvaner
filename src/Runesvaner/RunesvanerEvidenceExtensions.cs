namespace Runesvaner;

/// <summary>
/// Sends transport evidence to a scope that accepts it. Integrations call these helpers instead of casting,
/// so a recorder implementation that does not collect evidence is simply unaffected.
/// </summary>
public static class RunesvanerEvidenceExtensions
{
    /// <summary>Records a retry of a failed transport attempt when the scope collects evidence.</summary>
    /// <param name="request">The active request scope.</param>
    /// <param name="statusCode">HTTP status of the failed attempt.</param>
    /// <param name="retryAfter">Delay the provider asked for, when it sent one.</param>
    /// <param name="waited">Time actually spent between the failed attempt and the retry.</param>
    /// <param name="failedAtOffsetUs">Offset of the failed attempt from the start of the request.</param>
    /// <param name="mayBeBilled">Whether the failed attempt must be treated as possibly billed.</param>
    public static void RecordRetryIfSupported(
        this IRunesvanerRequest request,
        int statusCode,
        TimeSpan? retryAfter,
        TimeSpan waited,
        long failedAtOffsetUs,
        bool mayBeBilled)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request is IRunesvanerEvidenceSink sink)
        {
            sink.RecordRetry(statusCode, retryAfter, waited, failedAtOffsetUs, mayBeBilled);
        }

    }

    /// <summary>Records provider quota evidence when the scope collects it.</summary>
    /// <param name="request">The active request scope.</param>
    /// <param name="rateLimit">The parsed rate-limit fields for this response.</param>
    public static void RecordRateLimitIfSupported(
        this IRunesvanerRequest request,
        RunesvanerRateLimit rateLimit)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(rateLimit);

        if (request is IRunesvanerEvidenceSink sink)
        {
            sink.RecordRateLimit(rateLimit);
        }
    }

    /// <summary>Records a low-cardinality tag when the scope collects evidence.</summary>
    /// <param name="request">The active request scope.</param>
    /// <param name="key">Tag name.</param>
    /// <param name="value">Tag value.</param>
    public static void RecordTagIfSupported(this IRunesvanerRequest request, string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (request is IRunesvanerEvidenceSink sink)
        {
            sink.RecordTag(key, value);
        }
    }
}
