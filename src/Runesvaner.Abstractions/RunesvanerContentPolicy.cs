namespace Runesvaner;

/// <summary>
/// How prompt and completion text is captured. Bundling the mode with the redactor, the length bound, and the
/// hash salt keeps one decision in one place: <c>Full</c> capture without a redactor or a bound is how an
/// API key or a megabyte of pasted context ends up in a capture file, and until now the decorator API made the
/// mode easy to set and the safeguards impossible to set with it.
/// </summary>
public sealed record RunesvanerContentPolicy
{
    /// <summary>A policy that captures nothing.</summary>
    public static RunesvanerContentPolicy None { get; } = new() { Mode = ContentCaptureMode.None };

    /// <summary>Gets the capture mode.</summary>
    public ContentCaptureMode Mode { get; init; } = ContentCaptureMode.None;

    /// <summary>
    /// Gets the redactor applied to stored text. Defaults to the built-in secret redactor; the fallback for
    /// <c>Full</c> capture must not be "store the raw bytes".
    /// </summary>
    public IRunesvanerContentRedactor? Redactor { get; init; } = RunesvanerSecretRedactor.Shared;

    /// <summary>Gets the maximum number of characters stored per captured field.</summary>
    public int MaxCharacters { get; init; } = 8_192;

    /// <summary>
    /// Gets the salt keyed into content hashes. Defaults to a per-process random value so a capture file does
    /// not carry prompt-identifying hashes that outlive the run that could interpret them.
    /// </summary>
    public string Salt { get; init; } = RunesvanerIdentity.ProcessSalt;

    /// <summary>Builds a policy for the supplied mode with the default safeguards.</summary>
    /// <param name="mode">The capture mode.</param>
    public static RunesvanerContentPolicy For(ContentCaptureMode mode) => new() { Mode = mode };

    /// <summary>Captures one prompt and completion according to this policy.</summary>
    /// <param name="prompt">The prompt text as sent.</param>
    /// <param name="response">The completion text as received.</param>
    /// <returns>The content to record, or null when nothing is captured.</returns>
    public RunesvanerContentCapture? Capture(string? prompt, string? response)
        => Mode == ContentCaptureMode.None
            ? null
            : RunesvanerContentCaptureFactory.Create(prompt, response, Mode, Redactor, MaxCharacters, Salt);
}
