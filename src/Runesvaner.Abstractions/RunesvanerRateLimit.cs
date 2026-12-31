using System.Globalization;

namespace Runesvaner;

/// <summary>
/// A rate-limit field read from a provider response header, kept in the shape the provider sent it.
/// </summary>
/// <param name="Name">Header name, lowercased, spelled as the provider spelled it.</param>
/// <param name="Numeric">The parsed integer value, when the header carried one.</param>
/// <param name="Duration">The parsed interval, for the reset and window families.</param>
/// <param name="Text">The raw value when neither of the above applied, so a claim like <c>rejected</c> stays
/// visible instead of being dropped for not being a number.</param>
/// <remarks>
/// Fields are deliberately not folded into one limit/remaining pair. OpenAI reports per request and per token
/// quota over a window, Anthropic per token kind (<c>anthropic-ratelimit-input-tokens-limit</c>,
/// <c>...-output-tokens-limit</c>): collapsing those would produce a single number that describes no limit the
/// provider actually imposed.
/// </remarks>
public sealed record RunesvanerRateLimitField(
    string Name,
    long? Numeric,
    TimeSpan? Duration,
    string? Text);

/// <summary>
/// Quota evidence from one response: which limit fields existed, what they said, and how much time the provider
/// asked the caller to wait.
/// </summary>
/// <remarks>
/// docs/09-security-privacy.md §6.2 keeps raw header values out of the default export while the PRD asks for
/// "was this throttled, and by how much" as a provider reading. Both are served by storing the parsed numbers - a
/// remaining-request count carries no credential - and leaving the untouched strings to the header allowlist in
/// §3.3.
/// </remarks>
public sealed record RunesvanerRateLimit
{
    /// <summary>Gets the recognized fields, in the order the headers arrived.</summary>
    public IReadOnlyList<RunesvanerRateLimitField> Fields { get; init; } = [];

    /// <summary>
    /// Gets the server-directed backoff from <c>Retry-After</c>: a delay in seconds, or the distance to an
    /// HTTP-date deadline. null when the header was absent or unreadable.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>
    /// Gets whether any reported allowance had been used up, which is what the headers prove and nothing more. The
    /// HTTP status that goes with it is recorded separately: a zero remaining value with a 200 response means the
    /// next call is the one that gets rejected.
    /// </summary>
    public bool Throttled
    {
        get
        {
            foreach (var entry in Fields)
            {
                if (entry.Numeric == 0 && IsRemainingName(entry.Name))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Gets whether any value was understood, as opposed to the field names alone.</summary>
    public bool HasValues =>
        RetryAfter is not null
        || Fields.Any(entry => entry.Numeric is not null || entry.Duration is not null);

    /// <summary>
    /// Pairs a limit with the remaining allowance of the same tier, so "how close to quota was this call" reads
    /// as one number instead of two per-tier columns the reader has to line up by hand.
    /// </summary>
    /// <param name="fraction">Remaining divided by limit.</param>
    /// <param name="tier">The field the ratio was computed from, so it can be attributed.</param>
    /// <returns>True when a usable pair was found.</returns>
    public bool TryRemainingFraction(out double? fraction, out string tier)
    {
        fraction = null;
        tier = string.Empty;

        foreach (var entry in Fields)
        {
            if (entry.Numeric is not { } limit || !IsLimitName(entry.Name) || limit <= 0)
            {
                continue;
            }

            if (!TryRemainingNameFor(entry.Name, out var expected)
                || !TryFieldValue(expected, out var remaining))
            {
                continue;
            }

            fraction = (double)remaining / limit;
            tier = expected;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads recognized quota fields out of response headers.
    /// </summary>
    /// <param name="headers">Name/value pairs from one response; a null value is treated as absent.</param>
    /// <returns>The parsed evidence, or null when nothing recognized was present.</returns>
    public static RunesvanerRateLimit? FromHeaders(IEnumerable<KeyValuePair<string, string?>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        List<RunesvanerRateLimitField>? fields = null;
        TimeSpan? retryAfter = null;

        foreach (var header in headers)
        {
            var name = header.Key.Trim().ToLowerInvariant();

            if (name.Length == 0)
            {
                continue;
            }

            if (name == "retry-after")
            {
                retryAfter ??= ParseRetryAfter(header.Value);
                continue;
            }

            if (!IsRateLimitName(name))
            {
                continue;
            }

            var value = header.Value?.Trim();

            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            (fields ??= []).Add(ParseField(name, value));
        }

        if (fields is null && retryAfter is null)
        {
            return null;
        }

        return new RunesvanerRateLimit
        {
            Fields = fields is null ? [] : [.. fields],
            RetryAfter = retryAfter,
        };
    }

    /// <summary>
    /// Returns whether a header name belongs to a provider's quota reporting. Prefix-matched on purpose: a new
    /// tier or window from a provider this tool has not met yet should land as evidence rather than be filtered
    /// out by a list nobody updates.
    /// </summary>
    /// <param name="name">Lowercased header name.</param>
    /// <returns>True when the name is a quota header.</returns>
    public static bool IsRateLimitName(string name)
        => name.StartsWith("x-ratelimit", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("openai-model-ratelimit", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("anthropic-ratelimit", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ratelimit", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("x-customer-rate-limit", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("x-remaining-quota", StringComparison.OrdinalIgnoreCase);

    private static RunesvanerRateLimitField ParseField(string name, string value)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
        {
            // Plain numbers are seconds in the reset and window families; the unit comes from the name rather than
            // from guessing at the magnitude of the number.
            var duration = LooksLikeInterval(name)
                ? TimeSpan.FromSeconds(numeric)
                : (TimeSpan?)null;

            return new RunesvanerRateLimitField(name, numeric, duration, null);
        }

        // OpenAI spells intervals as compound text (2.4s, 2m40s, 1h), so the unit is inside the value.
        if (TryParseIntervalText(value, out var interval))
        {
            return new RunesvanerRateLimitField(name, null, interval, value);
        }

        // Anthropic gives resets as absolute ISO-8601 instants. Stored as the distance from now: a deadline is not
        // something a reader can compare against a duration column, and the record already carries its own start.
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var deadline))
        {
            var distance = deadline - DateTimeOffset.UtcNow;
            return new RunesvanerRateLimitField(
                name,
                null,
                distance > TimeSpan.Zero ? distance : TimeSpan.Zero,
                value);
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)
            && !double.IsNaN(real)
            && !double.IsInfinity(real))
        {
            return new RunesvanerRateLimitField(name, (long)real, null, null);
        }

        // Anything else is kept verbatim: a claim that is not a number is still evidence, and dropping it would
        // make the record look like the provider sent nothing.
        return new RunesvanerRateLimitField(name, null, null, value);
    }

    private static bool LooksLikeInterval(string name)
        => name.Contains("-reset", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-reset", StringComparison.OrdinalIgnoreCase)
            || name.Contains("-window-seconds", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-interval-usec", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses the compound interval text providers write into rate-limit reset headers, such as <c>2.4s</c> or
    /// <c>2m40s</c>. Units must descend (h, m, s) and at least one is required.
    /// </summary>
    private static bool TryParseIntervalText(string value, out TimeSpan interval)
    {
        interval = TimeSpan.Zero;

        var total = TimeSpan.Zero;
        var index = 0;
        var seen = 0;
        // Sentinel below every rank, so the first unit always passes the descending-size check below.
        var lastUnit = -1;

        while (index < value.Length)
        {
            var start = index;

            while (index < value.Length && (char.IsAsciiDigit(value[index]) || value[index] == '.'))
            {
                index++;
            }

            if (index == start || index >= value.Length)
            {
                return false;
            }

            var number = value[start..index];
            var unit = char.ToLowerInvariant(value[index]);

            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
                || double.IsNaN(amount)
                || double.IsInfinity(amount))
            {
                return false;
            }

            var rank = unit switch
            {
                'h' => 0,
                'm' => 1,
                's' => 2,
                _ => -1,
            };

            // Units must appear in descending size (1h2m3s), which is how the providers write them; an
            // out-of-order string is not an interval and is left as text rather than summed into a wrong number.
            if (rank < 0 || rank <= lastUnit)
            {
                return false;
            }

            lastUnit = rank;
            seen++;

            total += rank switch
            {
                0 => TimeSpan.FromHours(amount),
                1 => TimeSpan.FromMinutes(amount),
                _ => TimeSpan.FromSeconds(amount),
            };

            index++;
        }

        if (seen == 0)
        {
            return false;
        }

        interval = total;
        return true;
    }

    private static TimeSpan? ParseRetryAfter(string? value)
    {
        var text = value?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && !double.IsNaN(seconds)
            && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        // The date form is a deadline. It becomes a duration only against this machine's clock, so a skewed clock
        // turns it into a wrong wait rather than a missing one - clamped at zero and left otherwise unrecorded.
        if (DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var deadline))
        {
            var distance = deadline - DateTimeOffset.UtcNow;
            return distance > TimeSpan.Zero ? distance : TimeSpan.Zero;
        }

        return null;
    }

    /// <summary>
    /// Gives the remaining-quota header that pairs with a limit header. Each provider uses a fixed mirror of the
    /// same stem, so the name is derived rather than guessed from similarity: a prefix match would let
    /// <c>x-ratelimit-limit-tokens</c> borrow the requests allowance.
    /// </summary>
    private static bool TryRemainingNameFor(string limitName, out string remainingName)
    {
        foreach (var pair in Tiers)
        {
            if (limitName.EndsWith(pair.Limit, StringComparison.OrdinalIgnoreCase))
            {
                remainingName = string.Concat(
                    limitName.AsSpan(0, limitName.Length - pair.Limit.Length),
                    pair.Remaining);
                return true;
            }
        }

        remainingName = string.Empty;
        return false;
    }

    private bool TryFieldValue(string name, out long value)
    {
        var entry = Fields.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase) && candidate.Numeric is not null);

        value = entry?.Numeric ?? 0;
        return entry is not null;
    }

    private static readonly (string Limit, string Remaining)[] Tiers =
    [
        ("-limit-requests", "-remaining-requests"),
        ("-limit-tokens", "-remaining-tokens"),
        ("-limit", "-remaining"),
        ("limit", "remaining"),
    ];

    private static bool IsLimitName(string name)
        => name.EndsWith("limit", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("limit-requests", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("limit-tokens", StringComparison.OrdinalIgnoreCase);

    private static bool IsRemainingName(string name)
        => name.EndsWith("remaining", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("remaining-requests", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("remaining-tokens", StringComparison.OrdinalIgnoreCase);
}
