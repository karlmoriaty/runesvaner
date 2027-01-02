namespace Runesvaner;

/// <summary>Billing unit of a multimodal quantity (docs/14-hidden-requirements.md H-18).</summary>
public enum RunesvanerUnit
{
    /// <summary>
    /// A quantity was reported but its unit cannot be unified with the price table. The cost engine
    /// leaves such an item unpriced instead of assuming a unit.
    /// </summary>
    Unknown,

    /// <summary>Tokens.</summary>
    Tokens,

    /// <summary>Whole images.</summary>
    Images,

    /// <summary>Seconds of audio.</summary>
    Seconds,

    /// <summary>Characters of text.</summary>
    Characters
}

/// <summary>
/// Multimodal quantities reported for one request. Providers bill images and audio either as tokens or in
/// their own unit, so both the amount and the unit are recorded and matched against the price entry.
/// </summary>
/// <param name="ImageTokens">Image quantity counted in tokens.</param>
/// <param name="ImageCount">Image quantity counted as whole images.</param>
/// <param name="AudioTokens">Audio quantity counted in tokens.</param>
/// <param name="AudioSeconds">Audio quantity counted in seconds.</param>
/// <param name="Characters">Text quantity counted in characters, typically speech synthesis output.</param>
/// <param name="ImageUnit">Unit the image quantity was reported in.</param>
/// <param name="AudioUnit">Unit the audio quantity was reported in.</param>
public readonly record struct RunesvanerModalUsage(
    long? ImageTokens = null,
    long? ImageCount = null,
    long? AudioTokens = null,
    long? AudioSeconds = null,
    long? Characters = null,
    RunesvanerUnit ImageUnit = RunesvanerUnit.Unknown,
    RunesvanerUnit AudioUnit = RunesvanerUnit.Unknown);

/// <summary>
/// Prices for the quantities that are not plain text tokens. A rate applies only when the recorded usage
/// reports the matching unit, and a reported quantity with no rate stays unpriced rather than free.
/// </summary>
/// <param name="ImagePerMillion">Price per million image tokens.</param>
/// <param name="PricePerImage">Price for one image.</param>
/// <param name="AudioPerMillion">Price per million audio tokens.</param>
/// <param name="PricePerSecond">Price per second of audio.</param>
/// <param name="PricePerCharacter">Price per character of text.</param>
public sealed record RunesvanerModalPricing(
    decimal? ImagePerMillion = null,
    decimal? PricePerImage = null,
    decimal? AudioPerMillion = null,
    decimal? PricePerSecond = null,
    decimal? PricePerCharacter = null);

/// <summary>Itemized cost for the quantities that are not plain text tokens.</summary>
/// <param name="Image">Image cost, or null when an image quantity had no matching rate.</param>
/// <param name="Audio">Audio cost, or null when an audio quantity had no matching rate.</param>
/// <param name="Characters">Character-billed cost, or null when the quantity had no matching rate.</param>
public sealed record RunesvanerModalCost(
    decimal? Image = null,
    decimal? Audio = null,
    decimal? Characters = null);
