namespace Runesvaner;

/// <summary>Estimates token counts for a request whose provider response omitted usage.</summary>
/// <remarks>
/// An estimate is a fallback: provider-reported counts always win, and any count that is filled in
/// locally is reported through <see cref="RunesvanerUsage.Source"/> as
/// <see cref="UsageSource.Estimated"/> or <see cref="UsageSource.Mixed"/>. Implementations must be
/// deterministic and free of reflection, because costs derived from them are stored and aggregated.
/// See docs/06-observability-model.md §6.
/// </remarks>
public interface IRunesvanerTokenEstimator
{
    /// <summary>Gets the estimator identifier recorded in the <c>tokens.estimator</c> tag.</summary>
    string Version { get; }

    /// <summary>Estimates the tokens a prompt of the given text consumes.</summary>
    /// <param name="text">The prompt text. The text is not retained.</param>
    /// <returns>The estimated token count.</returns>
    long EstimateInput(ReadOnlySpan<char> text);

    /// <summary>Estimates the tokens a completion of the given text consumes.</summary>
    /// <param name="text">The completion text. The text is not retained.</param>
    /// <returns>The estimated token count.</returns>
    long EstimateOutput(ReadOnlySpan<char> text);
}

/// <summary>
/// Estimates tokens from characters: a token per CJK-scale character plus four ASCII characters per
/// token. It is deliberately table-free so it survives Native AOT and cost nothing per call.
/// </summary>
/// <remarks>
/// The heuristic is within roughly a factor of two of the tokenizer a text model uses for English and
/// East Asian text, which is enough to rank features by spend and to spot a runaway loop. It is not
/// enough to invoice against: reconciling with a provider bill requires reported usage.
/// </remarks>
public sealed class RunesvanerCharacterTokenEstimator : IRunesvanerTokenEstimator
{
    /// <summary>A shared instance; the estimator holds no state.</summary>
    public static RunesvanerCharacterTokenEstimator Shared { get; } = new();

    /// <summary>Gets the estimator version.</summary>
    public string Version => "characters-v1";

    /// <summary>Estimates the tokens a prompt of the given text consumes.</summary>
    public long EstimateInput(ReadOnlySpan<char> text) => Estimate(text);

    /// <summary>Estimates the tokens a completion of the given text consumes.</summary>
    public long EstimateOutput(ReadOnlySpan<char> text) => Estimate(text);

    private static long Estimate(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        var wide = 0;

        for (var i = 0; i < text.Length; i++)
        {
            // Characters outside the Latin-1 range are close to one token each in practice.
            if (text[i] > 0xFF)
            {
                wide++;
            }
        }

        var narrow = text.Length - wide;

        return wide + ((narrow + 3) / 4);
    }
}
