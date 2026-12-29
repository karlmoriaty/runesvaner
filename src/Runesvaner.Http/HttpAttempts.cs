using System.Net;

namespace Runesvaner.Http;

/// <summary>
/// Classifies transport statuses for retry and billing accounting. A 429 is retried but not billed, because
/// the provider rejects the request before inference; a 5xx, a timeout, or a conflict can follow a completed
/// generation, so its retry has to be treated as possible double billing
/// (docs/14-hidden-requirements.md H-19).
/// </summary>
internal static class HttpAttempts
{
    /// <summary>Returns whether the status means the attempt failed and a retry is expected.</summary>
    public static bool IsRetryableFailure(HttpStatusCode statusCode)
        => IsRetryableFailure((int)statusCode);

    /// <summary>Returns whether a retry of this attempt must be counted as possible double billing.</summary>
    public static bool ProbablyBilled(HttpStatusCode statusCode)
        => ProbablyBilled((int)statusCode);

    /// <summary>Returns whether the numeric status means a retry is expected.</summary>
    public static bool IsRetryableFailure(int statusCode)
        => statusCode switch
        {
            // 408 Request Timeout, 409 Conflict, 425 Too Early, 429 Too Many Requests.
            408 or 409 or 425 or 429 => true,

            // 5xx: the provider may have completed the generation before failing.
            >= 500 and <= 599 => true,
            _ => false,
        };

    /// <summary>
    /// Returns whether the numeric status may already have been billed. A 429 is excluded because the
    /// rejection happens before inference, while 408, 409, and any 5xx can follow a finished generation and
    /// therefore make a retry a duplicate charge.
    /// </summary>
    public static bool ProbablyBilled(int statusCode)
        => statusCode switch
        {
            408 or 409 => true,
            >= 500 and <= 599 => true,
            _ => false,
        };
}
