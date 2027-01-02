namespace Runesvaner;

/// <summary>How much prompt and response content is captured.</summary>
public enum ContentCaptureMode
{
    /// <summary>No prompt or response content is captured (default).</summary>
    None,

    /// <summary>Only lengths and hashes are captured.</summary>
    Metadata,

    /// <summary>Full prompt and response text is captured. Use with explicit consent.</summary>
    Full
}

/// <summary>Captured prompt and response content according to the capture mode.</summary>
/// <param name="PromptLength">Character length of the prompt as sent, before any redaction.</param>
/// <param name="PromptHash">Salted truncated hash of the prompt, or null when hashing is off.</param>
/// <param name="Prompt">Redacted prompt text; null unless <see cref="ContentCaptureMode.Full"/>.</param>
/// <param name="ResponseLength">Character length of the completion as received.</param>
/// <param name="ResponseHash">Salted truncated hash of the completion, or null when hashing is off.</param>
/// <param name="Response">Redacted completion text; null unless <see cref="ContentCaptureMode.Full"/>.</param>
/// <param name="RedactorVersion">Version of the redactor applied to stored text, or null if none ran.</param>
/// <param name="PromptTruncated">True when the stored prompt was cut at the configured length limit.</param>
/// <param name="ResponseTruncated">True when the stored completion was cut at the configured length limit.</param>
public sealed record RunesvanerContentCapture(
    int PromptLength,
    string? PromptHash,
    string? Prompt,
    int ResponseLength,
    string? ResponseHash,
    string? Response,
    string? RedactorVersion = null,
    bool PromptTruncated = false,
    bool ResponseTruncated = false);

/// <summary>
/// Scrubs secrets out of captured text. docs/09-security-privacy.md §12 requires a redactor to run before
/// content leaves the process, and §3.4 rules that keys and cookies must not appear in anything the tool
/// writes; <c>ContentCaptureMode.Full</c> captures user-supplied prompts verbatim, which is exactly where an
/// API key pasted into a prompt would otherwise be persisted.
/// </summary>
public interface IRunesvanerContentRedactor
{
    /// <summary>Gets the redactor version, recorded so a capture states which rules produced it.</summary>
    string Version { get; }

    /// <summary>Returns the text with recognized secrets replaced.</summary>
    /// <param name="text">The candidate text.</param>
    string Redact(string text);
}