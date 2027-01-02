namespace Runesvaner;

/// <summary>Fills the token counts a provider response did not report.</summary>
public static class RunesvanerUsageEstimator
{
    /// <summary>
    /// Returns usage with any missing input or output count replaced by an estimate.
    /// </summary>
    /// <param name="reported">Usage as reported by the provider, or null when it said nothing.</param>
    /// <param name="prompt">The prompt text used for the estimate. It is not retained.</param>
    /// <param name="completion">The completion text used for the estimate. It is not retained.</param>
    /// <param name="estimator">The estimator to apply, or null to keep reported usage untouched.</param>
    /// <returns>
    /// The usage to record. <see cref="RunesvanerUsage.Source"/> reports
    /// <see cref="UsageSource.Estimated"/> when nothing came from the provider and
    /// <see cref="UsageSource.Mixed"/> when only part of it did. Cached and reasoning counts are
    /// never estimated, because only the provider can know whether a prefix hit or a hidden chain ran.
    /// </returns>
    public static RunesvanerUsage? Fill(
        RunesvanerUsage? reported,
        string? prompt,
        string? completion,
        IRunesvanerTokenEstimator? estimator)
    {
        if (estimator is null)
        {
            return reported;
        }

        long? inputValue = null;
        long? outputValue = null;
        var estimated = false;

        if (reported?.InputTokens is null && !string.IsNullOrEmpty(prompt))
        {
            inputValue = estimator.EstimateInput(prompt.AsSpan());
            estimated = true;
        }

        if (reported?.OutputTokens is null && !string.IsNullOrEmpty(completion))
        {
            outputValue = estimator.EstimateOutput(completion.AsSpan());
            estimated = true;
        }

        if (!estimated)
        {
            return reported;
        }

        // The provider side is kept where it exists; only the two missing counts are estimated. Cached,
        // reasoning, and multimodal quantities pass through untouched, because none of them can be derived
        // from a text length.
        var inputTokens = reported?.InputTokens ?? inputValue;
        var outputTokens = reported?.OutputTokens ?? outputValue;

        var source = reported is null || (reported.Value.InputTokens is null && reported.Value.OutputTokens is null)
            ? UsageSource.Estimated
            : UsageSource.Mixed;

        return new RunesvanerUsage(
            inputTokens,
            outputTokens,
            reported?.CachedInputTokens,
            reported?.ReasoningTokens,
            source,
            reported?.Modal ?? default);
    }
}
