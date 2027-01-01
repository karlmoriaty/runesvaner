using Microsoft.Extensions.AI;

namespace Runesvaner.MicrosoftExtensionsAI;

/// <summary>EmbeddingGeneratorBuilder extensions for Runesvaner recording.</summary>
public static class RunesvanerEmbeddingGeneratorBuilderExtensions
{
    /// <summary>Adds recording with an explicit recorder instance.</summary>
    public static EmbeddingGeneratorBuilder<string, Embedding<float>> UseRunesvaner(
        this EmbeddingGeneratorBuilder<string, Embedding<float>> builder,
        IRunesvanerRecorder recorder,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null,
        IRunesvanerTokenEstimator? estimator = null,
        MultimodalUsageMode multimodal = MultimodalUsageMode.AdditionalCounts,
        ContentCaptureMode contentCapture = ContentCaptureMode.None,
        RunesvanerContentPolicy? content = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(recorder);

        builder.Use(inner => new RunesvanerEmbeddingGenerator(
            inner,
            recorder,
            provider,
            endpoint,
            tags,
            estimator,
            multimodal,
            contentCapture,
            content));
        return builder;
    }

    /// <summary>Adds recording and resolves the recorder from dependency injection.</summary>
    public static EmbeddingGeneratorBuilder<string, Embedding<float>> UseRunesvaner(
        this EmbeddingGeneratorBuilder<string, Embedding<float>> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Use((inner, services) =>
        {
            var recorder = services.GetService(typeof(IRunesvanerRecorder)) as IRunesvanerRecorder
                ?? throw new InvalidOperationException(
                    "IRunesvanerRecorder is not registered. Call AddRunesvaner() before building the embedding generator.");

            var options = services.GetService(typeof(RunesvanerOptions)) as RunesvanerOptions;

            return new RunesvanerEmbeddingGenerator(
                inner,
                recorder,
                options?.Provider,
                options?.Endpoint,
                estimator: options?.TokenEstimator,
                multimodal: options?.MultimodalUsage ?? MultimodalUsageMode.AdditionalCounts,

                // The configured capture mode has to reach this decorator too: otherwise ContentCapture.Metadata
                // or .Full in AddRunesvaner would silently apply to chat calls and not to embedding calls, and an
                // operator auditing what left their document set would get a half answer.
                content: options?.BuildContentPolicy());
        });

        return builder;
    }
}