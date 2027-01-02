using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Runesvaner;

/// <summary>
/// Replaces recognized secrets in captured text. Applied to prompt and completion text in
/// <see cref="ContentCaptureMode.Full"/>, where user-authored content is stored verbatim and an API key pasted
/// into a prompt would otherwise sit in the capture file forever (docs/09-security-privacy.md §3.4).
/// </summary>
/// <remarks>
/// Patterns are deliberately conservative: they replace what is unmistakably a credential and leave ordinary
/// prose alone, because a redactor that mangles captured text destroys the diagnostic value the mode exists to
/// provide. Supply <see cref="IRunesvanerContentRedactor"/> through
/// <see cref="RunesvanerContentPolicy.Redactor"/> to extend it for an organisation's own formats.
/// </remarks>
public sealed partial class RunesvanerSecretRedactor : IRunesvanerContentRedactor
{
    /// <summary>A redactor instance shared by all captures.</summary>
    public static RunesvanerSecretRedactor Shared { get; } = new();

    /// <inheritdoc />
    public string Version => "secrets-v1";

    /// <inheritdoc />
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var redacted = AssignPattern().Replace(text, match => $"{match.Groups[1].Value}=***");
        redacted = BearerPattern().Replace(redacted, "Bearer ***");
        redacted = ProviderKeyPattern().Replace(redacted, "***KEY***");
        redacted = AwsAccessKeyPattern().Replace(redacted, "AKIA***");
        redacted = CookiePattern().Replace(redacted, match => $"{match.Groups[1].Value}=***");
        redacted = PrivateKeyPattern().Replace(redacted, "***PRIVATE KEY***");
        redacted = JwtPattern().Replace(redacted, "***JWT***");

        return redacted;
    }

    // key: value / key=value pairs whose name is credential-shaped.
    [GeneratedRegex(@"(?im)\b(authorization|api[_-]?key|secret[_-]?key|client[_-]?secret|access[_-]?token|password|passwd)\b\s*[=:]\s*[^\s,;""']+",
        RegexOptions.CultureInvariant)]
    private static partial Regex AssignPattern();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    // Provider key prefixes: OpenAI/Anthropic sk-, Slack xox, Google AIza.
    [GeneratedRegex(@"\b(sk|pk)-(live|test|proj)?-?[A-Za-z0-9_-]{12,}|\bxox[abpsr]-[A-Za-z0-9-]{8,}|\bAIza[0-9A-Za-z_-]{30,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProviderKeyPattern();

    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyPattern();

    [GeneratedRegex(@"(?i)\b(cookie|set-cookie)\s*[=:]\s*[^\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex CookiePattern();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyPattern();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex JwtPattern();
}

/// <summary>Builds captured content with hashing, redaction, and a length bound applied.</summary>
public static class RunesvanerContentCaptureFactory
{
    /// <summary>Number of hex characters stored for a content hash.</summary>
    public const int HashHexLength = 16;

    /// <summary>
    /// Builds the captured content. Hashes are keyed with the process identification salt rather than plain
    /// SHA-256 of the text: an unsalted truncated hash of a short prompt is reversible by dictionary, which
    /// would leak the prompt through the "metadata only" mode that exists precisely to avoid storing it.
    /// </summary>
    /// <param name="prompt">The prompt text as sent.</param>
    /// <param name="response">The completion text as received.</param>
    /// <param name="mode">Configured capture mode.</param>
    /// <param name="redactor">Redactor applied to stored text; may be null.</param>
    /// <param name="maxCharacters">Maximum stored characters per field.</param>
    /// <param name="salt">Salt keyed into the content hash.</param>
    /// <returns>The content to record, or null when the mode captures nothing.</returns>
    public static RunesvanerContentCapture? Create(
        string? prompt,
        string? response,
        ContentCaptureMode mode,
        IRunesvanerContentRedactor? redactor,
        int maxCharacters,
        string salt)
    {
        if (mode == ContentCaptureMode.None)
        {
            return null;
        }

        ArgumentException.ThrowIfNullOrEmpty(salt);
        if (maxCharacters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters), maxCharacters, "Capture length must be positive.");
        }

        var promptText = prompt ?? string.Empty;
        var responseText = response ?? string.Empty;

        string? storedPrompt = null;
        string? storedResponse = null;
        var promptTruncated = false;
        var responseTruncated = false;

        if (mode == ContentCaptureMode.Full)
        {
            (storedPrompt, promptTruncated) = Prepare(promptText, redactor, maxCharacters);
            (storedResponse, responseTruncated) = Prepare(responseText, redactor, maxCharacters);
        }

        return new RunesvanerContentCapture(
            promptText.Length,
            Hash(promptText, salt),
            storedPrompt,
            responseText.Length,
            Hash(responseText, salt),
            storedResponse,
            mode == ContentCaptureMode.Full ? redactor?.Version : null,
            promptTruncated,
            responseTruncated);
    }

    /// <summary>Returns the keyed, truncated hash of one captured field.</summary>
    /// <param name="text">The text to hash.</param>
    /// <param name="salt">Key used for the hash.</param>
    public static string Hash(string text, string salt)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrEmpty(salt);

        // Only the front of a very long field is hashed: the hash identifies the content, and hashing
        // megabytes of pasted context on the request thread is not the profiler's job.
        var sample = text.Length <= 65_536 ? text : text[..65_536];
        return RunesvanerIdentity.Hash(sample, salt);
    }

    private static (string? Text, bool Truncated) Prepare(
        string text,
        IRunesvanerContentRedactor? redactor,
        int maxCharacters)
    {
        var scrubbed = redactor?.Redact(text) ?? text;

        // Length is measured after redaction: a caller comparing the stored text against PromptLength has to
        // know when the difference came from a replacement rather than from a cut.
        if (scrubbed.Length <= maxCharacters)
        {
            return (scrubbed, false);
        }

        return (scrubbed[..maxCharacters], true);
    }
}

/// <summary>Keyed hashing for identifiers and captured content.</summary>
public static class RunesvanerIdentity
{
    /// <summary>
    /// Fallback salt for the lifetime of a process. Random on purpose: without an explicitly configured
    /// salt, two runs must not be joinable by tenant or by prompt hash, which is the safe direction to
    /// fail in (docs/09-security-privacy.md §3.2).
    /// </summary>
    public static string ProcessSalt { get; } =
        Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    /// <summary>Returns the keyed, 16-hex digest docs/09 specifies for identifiers.</summary>
    /// <param name="value">The value to digest.</param>
    /// <param name="salt">The salt keying the digest.</param>
    public static string Hash(string value, string salt)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrEmpty(salt);

        var digest = System.Security.Cryptography.HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(salt),
            Encoding.UTF8.GetBytes(value));

        return Convert.ToHexStringLower(digest)[..16];
    }
}
