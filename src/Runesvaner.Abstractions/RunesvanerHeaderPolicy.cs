using System.Globalization;

namespace Runesvaner;

/// <summary>Which side of the exchange a captured header came from.</summary>
public enum RunesvanerHeaderDirection
{
    /// <summary>A header the application sent.</summary>
    Request,

    /// <summary>A header the provider returned.</summary>
    Response
}

/// <summary>
/// Decides which HTTP headers may be stored, under which tag name, and in what form.
/// </summary>
/// <remarks>
/// Two-sided by design (docs/09-security-privacy.md §3.3): an operator names the headers they want, and the
/// fixed denylist is applied on top of that rather than underneath it. A denylisted name is refused even when it
/// appears in the allowlist - allowing <c>Authorization</c> means putting bearer tokens into a file that gets
/// emailed, and an operator who reads §3.3 is not the person who ends up doing it by accident.
/// </remarks>
public sealed class RunesvanerHeaderPolicy
{
    /// <summary>The tag namespace captured headers live in.</summary>
    public const string TagPrefix = "header.";

    /// <summary>Appended to a value that was cut at the length bound.</summary>
    public const string TruncatedMarker = "…";

    /// <summary>How many headers this policy stores for one request by default.</summary>
    public const int DefaultMaxValues = 32;

    /// <summary>How long one stored value may be by default.</summary>
    public const int DefaultMaxLength = 512;

    private readonly HashSet<string> _request;
    private readonly HashSet<string> _response;
    private readonly IRunesvanerContentRedactor _redactor;

    /// <summary>Creates a policy from two allowlists.</summary>
    /// <param name="requestHeaders">Request header names to capture; null or empty captures none.</param>
    /// <param name="responseHeaders">Response header names to capture; null or empty captures none.</param>
    /// <param name="maxValues">How many headers may be stored for one request.</param>
    /// <param name="maxValueLength">How long one stored value may be.</param>
    /// <param name="redactor">Scrubber applied to stored values, or null for the shared secret redactor.</param>
    public RunesvanerHeaderPolicy(
        IEnumerable<string>? requestHeaders = null,
        IEnumerable<string>? responseHeaders = null,
        int maxValues = DefaultMaxValues,
        int maxValueLength = DefaultMaxLength,
        IRunesvanerContentRedactor? redactor = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxValues, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxValueLength, 1);

        _request = ToSet(requestHeaders);
        _response = ToSet(responseHeaders);
        MaxValues = maxValues;
        MaxValueLength = maxValueLength;

        // Values are the risky half: a provider echo, a client hint, or a user-agent can carry an identifier, and
        // a redactor is the only thing between that and a capture file (§3.4).
        _redactor = redactor ?? RunesvanerSecretRedactor.Shared;
    }

    /// <summary>Gets a policy that captures nothing, which is the default for every configuration.</summary>
    public static RunesvanerHeaderPolicy None { get; } = new();

    /// <summary>Gets how many headers may be stored for one request.</summary>
    public int MaxValues { get; }

    /// <summary>Gets the stored length bound.</summary>
    public int MaxValueLength { get; }

    /// <summary>Gets whether this policy would capture anything at all.</summary>
    public bool IsEmpty => _request.Count == 0 && _response.Count == 0;

    /// <summary>
    /// Names the tag a header would be stored under, or null when it must not be stored.
    /// </summary>
    /// <param name="direction">Which side of the exchange the header came from.</param>
    /// <param name="name">The header name as it appeared on the wire.</param>
    /// <returns>A tag name in the <c>header.</c> namespace, or null.</returns>
    /// <remarks>
    /// The direction is part of the name because the same header can legitimately appear in both lists -
    /// <c>accept-encoding</c> sent and <c>content-encoding</c> returned, or one name the operator allowlisted both
    /// ways - and a single namespace would let whichever was written last silently replace the other.
    /// </remarks>
    public string? TagName(RunesvanerHeaderDirection direction, string name)
    {
        // IsUsableName covers the empty case and the length bound, so one check owns both.
        if (!RunesvanerRedaction.IsUsableName(name) || RunesvanerRedaction.IsSensitiveHeader(name))
        {
            return null;
        }

        var set = direction == RunesvanerHeaderDirection.Request ? _request : _response;
        var key = name.Trim().ToLowerInvariant();

        // The denylist is absolute even though the configured names were checked at startup: a policy built by
        // hand must not be able to store a cookie.
        if (!set.Contains(key))
        {
            return null;
        }

        return TagPrefix
            + (direction == RunesvanerHeaderDirection.Request ? "request." : "response.")
            + key;
    }

    /// <summary>
    /// Produces the value to store, scrubbed and bounded, or null when nothing should be stored.
    /// </summary>
    /// <param name="value">The header value as it appeared on the wire.</param>
    /// <returns>The storable value, or null.</returns>
    public string? Value(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();

        // A header value that contains a control character is not a header value; storing it verbatim would put
        // arbitrary bytes into a tag, and a capture is shared with other people.
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                return null;
            }
        }

        var redacted = _redactor.Redact(text);

        return redacted.Length <= MaxValueLength
            ? redacted
            : string.Concat(redacted.AsSpan(0, MaxValueLength), TruncatedMarker);
    }

    /// <summary>
    /// Reports allowlisted names that the fixed denylist forbids, so configuration can fail loudly instead of
    /// quietly dropping the header the operator believes they are collecting.
    /// </summary>
    /// <returns>The offending names, in the order configured, empty when the configuration is usable.</returns>
    public IReadOnlyList<string> FindForbidden()
    {
        var forbidden = new List<string>();

        foreach (var name in _request.Order(StringComparer.Ordinal))
        {
            AddIfForbidden(forbidden, name);
        }

        foreach (var name in _response.Order(StringComparer.Ordinal))
        {
            AddIfForbidden(forbidden, name);
        }

        return forbidden;
    }

    private static void AddIfForbidden(List<string> forbidden, string name)
    {
        // Either reason is a refusal that would otherwise be silent: a denylisted name is dropped by policy, and
        // a name with characters that cannot appear on the wire can never match a real header.
        if (RunesvanerRedaction.IsSensitiveHeader(name) || !RunesvanerRedaction.IsUsableName(name))
        {
            forbidden.Add(name);
        }
    }

    /// <summary>Gets the request-side allowlist, lowercased.</summary>
    /// <returns>The configured names.</returns>
    public string[] RequestNames()
        => [.. _request];

    /// <summary>Gets the response-side allowlist, lowercased.</summary>
    /// <returns>The configured names.</returns>
    public string[] ResponseNames()
        => [.. _response];

    private static HashSet<string> ToSet(IEnumerable<string>? names)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (names is null)
        {
            return set;
        }

        foreach (var name in names)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                set.Add(name.Trim());
            }
        }

        return set;
    }
}
