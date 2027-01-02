using Microsoft.SemanticKernel.ChatCompletion;

namespace Runesvaner.SemanticKernel;

/// <summary>Extension methods for wrapping Semantic Kernel chat completion services.</summary>
public static class RunesvanerChatCompletionServiceExtensions
{
    /// <summary>Wraps a chat completion service with Runesvaner recording.</summary>
    /// <param name="inner">The service to call.</param>
    /// <param name="recorder">The recorder that opens each request scope.</param>
    /// <param name="provider">Provider used for price lookup.</param>
    /// <param name="endpoint">Endpoint recorded with each call, stripped of its query.</param>
    /// <param name="tags">Tags attached to every recorded call.</param>
    /// <param name="contentCapture">How much prompt and completion text to store.</param>
    /// <param name="usageExtractor">
    /// Reads usage from a connector specific metadata object; see
    /// <see cref="RunesvanerChatCompletionService"/>.
    /// </param>
    /// <param name="estimator">Estimates token counts the connector omitted.</param>
    /// <param name="multimodal">How much multimodal usage to read from the provider report.</param>
    public static IChatCompletionService AsRunesvaner(
        this IChatCompletionService inner,
        IRunesvanerRecorder recorder,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null,
        ContentCaptureMode contentCapture = ContentCaptureMode.None,
        Func<object?, RunesvanerUsage?>? usageExtractor = null,
        IRunesvanerTokenEstimator? estimator = null,
        MultimodalUsageMode multimodal = MultimodalUsageMode.AdditionalCounts)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(recorder);

        return new RunesvanerChatCompletionService(
            inner,
            recorder,
            provider,
            endpoint,
            tags,
            contentCapture,
            usageExtractor,
            estimator,
            multimodal);
    }
}