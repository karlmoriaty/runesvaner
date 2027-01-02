using Microsoft.Extensions.AI;

namespace Runesvaner.MicrosoftExtensionsAI;

/// <summary>ChatClientBuilder extensions for Runesvaner recording.</summary>
public static class RunesvanerChatClientBuilderExtensions
{
    /// <summary>Adds recording with an explicit recorder instance.</summary>
    /// <param name="builder">The builder to extend.</param>
    /// <param name="recorder">The recorder that opens each request scope.</param>
    /// <param name="provider">Provider used for price lookup.</param>
    /// <param name="endpoint">Endpoint recorded with each call, stripped of its query.</param>
    /// <param name="tags">Tags attached to every recorded call.</param>
    /// <param name="estimator">Estimates token counts the provider omitted.</param>
    /// <param name="multimodal">How much multimodal usage to read from the provider report.</param>
    public static ChatClientBuilder UseRunesvaner(
        this ChatClientBuilder builder,
        IRunesvanerRecorder recorder,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null,
        IRunesvanerTokenEstimator? estimator = null,
        MultimodalUsageMode multimodal = MultimodalUsageMode.AdditionalCounts)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(recorder);

        return builder.Use(inner => new RunesvanerChatClient(
            inner,
            recorder,
            estimator: estimator,
            provider: provider,
            endpoint: endpoint,
            tags: tags,
            multimodal: multimodal));
    }

        /// <summary>
    /// Builds the capture policy from the registered options, so the redactor, length bound, and hash salt
    /// configured once in AddRunesvaner are what every decorated client applies.
    /// </summary>
    private static RunesvanerContentPolicy? ToContentPolicy(RunesvanerOptions? options)
        => options is null
            ? null
            : new RunesvanerContentPolicy
            {
                Mode = options.ContentCapture,
                Redactor = options.ContentRedactor,
                MaxCharacters = options.MaxCapturedCharacters,
                Salt = options.IdentificationSalt ?? RunesvanerIdentity.ProcessSalt,
            };

    /// <summary>Adds recording and resolves the recorder from dependency injection.</summary>
    public static ChatClientBuilder UseRunesvaner(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Use((inner, services) =>
        {
            var recorder = services.GetService(typeof(IRunesvanerRecorder)) as IRunesvanerRecorder
                ?? throw new InvalidOperationException(
                    "IRunesvanerRecorder is not registered. Call AddRunesvaner() before building the chat client.");

            var options = services.GetService(typeof(RunesvanerOptions)) as RunesvanerOptions;

            return new RunesvanerChatClient(
                inner,
                recorder,
                content: ToContentPolicy(options),
                provider: string.IsNullOrEmpty(options?.Provider) ? null : options!.Provider,
                endpoint: options?.Endpoint,
                estimator: options?.TokenEstimator,
                multimodal: options?.MultimodalUsage ?? MultimodalUsageMode.AdditionalCounts);
        });
    }
}