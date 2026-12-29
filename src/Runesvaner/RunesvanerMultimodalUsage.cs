namespace Runesvaner;

/// <summary>How much multimodal usage an integration reads out of a provider's usage report.</summary>
public enum MultimodalUsageMode
{
    /// <summary>
    /// Read nothing multimodal. Text counts stay as they are, and a model that bills images or audio in its
    /// own unit must call <c>IRunesvanerRequest.RecordUsage</c> itself.
    /// </summary>
    None,

    /// <summary>
    /// Read <c>UsageDetails.AdditionalCounts</c>, the stable extension point. This is the default because it
    /// depends on no experimental API surface.
    /// </summary>
    AdditionalCounts,

    /// <summary>
    /// Additionally read the typed audio counts. Microsoft.Extensions.AI guards those properties with the
    /// <c>MEAI001</c> experimental diagnostic, so a provider update may rename or remove them.
    /// </summary>
    ExperimentalTypedCounts
}

/// <summary>
/// Extracts multimodal quantities from a provider usage report. Providers bill images and audio as tokens,
/// images, seconds, or characters, and a quantity whose unit cannot be determined is recorded without one so
/// the cost engine leaves it unpriced (docs/14-hidden-requirements.md H-18).
/// </summary>
public static class RunesvanerMultimodalUsage
{
    /// <summary>Accepted keys for an image quantity counted in tokens.</summary>
    public static readonly string[] ImageTokenKeys = ["image_tokens", "image_input_tokens", "image_output_tokens"];

    /// <summary>Accepted keys for an image quantity counted as whole images.</summary>
    public static readonly string[] ImageCountKeys = ["images", "image_count", "generated_images"];

    /// <summary>Accepted keys for an audio quantity counted in tokens.</summary>
    public static readonly string[] AudioTokenKeys = ["audio_tokens", "audio_input_tokens", "audio_output_tokens"];

    /// <summary>Accepted keys for an audio quantity measured in seconds.</summary>
    public static readonly string[] AudioSecondKeys = ["audio_seconds", "audio_duration_seconds"];

    /// <summary>Accepted keys for a text quantity measured in characters.</summary>
    public static readonly string[] CharacterKeys = ["characters", "input_characters", "output_characters"];

    /// <summary>
    /// Reads the multimodal part of a usage report.
    /// </summary>
    /// <param name="counts">The provider's additional counts, or null when it reported none.</param>
    /// <param name="mode">How much to read.</param>
    /// <param name="inputAudioTokens">Typed audio input tokens, used only in the experimental mode.</param>
    /// <param name="outputAudioTokens">Typed audio output tokens, used only in the experimental mode.</param>
    /// <returns>The quantities found, each with the unit it was reported in.</returns>
    public static RunesvanerModalUsage Extract(
        IReadOnlyDictionary<string, long>? counts,
        MultimodalUsageMode mode = MultimodalUsageMode.AdditionalCounts,
        long? inputAudioTokens = null,
        long? outputAudioTokens = null)
    {
        if (mode == MultimodalUsageMode.None)
        {
            return default;
        }

        long? typedAudio = mode == MultimodalUsageMode.ExperimentalTypedCounts
            ? Add(inputAudioTokens, outputAudioTokens)
            : null;

        var imageTokens = Sum(counts, ImageTokenKeys);
        var imageCount = Sum(counts, ImageCountKeys);
        var audioTokens = Add(Sum(counts, AudioTokenKeys), typedAudio);
        var audioSeconds = Sum(counts, AudioSecondKeys);
        var characters = Sum(counts, CharacterKeys);

        return new RunesvanerModalUsage
        {
            ImageTokens = imageTokens,
            ImageCount = imageCount,
            AudioTokens = audioTokens,
            AudioSeconds = audioSeconds,
            Characters = characters,
            ImageUnit = imageTokens is not null
                ? RunesvanerUnit.Tokens
                : imageCount is not null
                    ? RunesvanerUnit.Images
                    : RunesvanerUnit.Unknown,
            AudioUnit = audioTokens is not null
                ? RunesvanerUnit.Tokens
                : audioSeconds is not null
                    ? RunesvanerUnit.Seconds
                    : RunesvanerUnit.Unknown,
        };
    }

    private static long? Add(long? left, long? right)
        => left is null ? right : right is null ? left : left.Value + right.Value;

    /// <summary>Sums every matching key, because a provider may report both directions separately.</summary>
    private static long? Sum(IReadOnlyDictionary<string, long>? counts, string[] keys)
    {
        if (counts is not { Count: > 0 })
        {
            return null;
        }

        long? total = null;

        foreach (var entry in counts)
        {
            for (var i = 0; i < keys.Length; i++)
            {
                if (string.Equals(entry.Key, keys[i], StringComparison.OrdinalIgnoreCase))
                {
                    total = total is null ? entry.Value : total.Value + entry.Value;
                    break;
                }
            }
        }

        return total;
    }
}
