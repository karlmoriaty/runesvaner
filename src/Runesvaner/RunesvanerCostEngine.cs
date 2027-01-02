namespace Runesvaner;

/// <summary>Computes itemized costs from token usage and a price entry.</summary>
public static class RunesvanerCostEngine
{
    private const decimal Million = 1_000_000m;

    /// <summary>Calculates a cost breakdown; returns Unknown when no price entry matches.</summary>
    public static CostBreakdown Calculate(
        RunesvanerUsage usage,
        PriceEntry? entry,
        string priceTableVersion,
        string currency = "USD")
    {
        if (entry is null)
        {
            return new CostBreakdown(
                currency,
                null,
                null,
                null,
                null,
                null,
                CostStatus.Unknown,
                priceTableVersion);
        }

        var input = usage.InputTokens;
        var output = usage.OutputTokens;
        var cached = usage.CachedInputTokens ?? 0;
        var nonCached = Math.Max(0, (input ?? 0) - cached);

        var inputCost = input is null
            ? (decimal?)null
            : TieredInputCost(nonCached, entry);

        var cachedCost = usage.CachedInputTokens is null
            ? (decimal?)null
            : cached * entry.CachedInputPerMillion / Million;

        var outputCost = output is null
            ? (decimal?)null
            : output.Value * entry.OutputPerMillion / Million;

        decimal? reasoningCost = null;
        var reasoningUnpriced = false;
        if (usage.ReasoningTokens is { } reasoningTokens)
        {
            if (entry.ReasoningIncludedInOutput)
            {
                // The provider already prices reasoning inside the output rate, so this zero is a
                // statement about the provider, not a missing number.
                reasoningCost = 0m;
            }
            else if (entry.ReasoningPerMillion is { } reasoningRate)
            {
                reasoningCost = reasoningTokens * reasoningRate / Million;
            }
            else
            {
                // No rate and not included in output: an unknown price must not silently become free.
                reasoningUnpriced = true;
            }
        }

        var status = input is null || output is null || reasoningUnpriced
            ? CostStatus.Partial
            : CostStatus.Known;

        var (imageCost, audioCost, characterCost, modalUnpriced) = ModalCost(usage.Modal, entry);

        // A quantity whose unit cannot be unified is left unpriced, which makes the ledger partial
        // rather than quietly cheaper than the invoice (docs/14-hidden-requirements.md H-18).
        if (modalUnpriced && status == CostStatus.Known)
        {
            status = CostStatus.Partial;
        }

        decimal? total = null;
        if (inputCost is not null || cachedCost is not null || outputCost is not null || reasoningCost is not null
            || imageCost is not null || audioCost is not null || characterCost is not null)
        {
            total = (inputCost ?? 0m) + (cachedCost ?? 0m) + (outputCost ?? 0m) + (reasoningCost ?? 0m)
                + (imageCost ?? 0m) + (audioCost ?? 0m) + (characterCost ?? 0m);
            if (entry.BatchDiscount > 0m)
            {
                total *= 1m - entry.BatchDiscount;
            }
        }

        var modal = imageCost is null && audioCost is null && characterCost is null
            ? null
            : new RunesvanerModalCost(Round6(imageCost), Round6(audioCost), Round6(characterCost));

        return new CostBreakdown(
            currency,
            Round6(inputCost),
            Round6(cachedCost),
            Round6(outputCost),
            Round6(reasoningCost),
            Round6(total),
            status,
            priceTableVersion,
            $"{entry.Provider}/{entry.Model}",
            modal);
    }

    /// <summary>
    /// Prices images, audio, and characters. Only a quantity whose recorded unit has a rate on the entry is
    /// priced; anything else is reported as unpriced so the caller can mark the breakdown partial.
    /// </summary>
    private static (decimal? Image, decimal? Audio, decimal? Characters, bool Unpriced) ModalCost(
        RunesvanerModalUsage modal,
        PriceEntry entry)
    {
        var pricing = entry.Modal;
        var unpriced = false;

        decimal? Image()
        {
            if (modal.ImageTokens is { } tokens)
            {
                if (pricing?.ImagePerMillion is { } perMillion)
                {
                    return tokens * perMillion / Million;
                }

                unpriced = true;
            }

            if (modal.ImageCount is { } count)
            {
                if (pricing?.PricePerImage is { } perImage && modal.ImageUnit is RunesvanerUnit.Images or RunesvanerUnit.Unknown)
                {
                    return count * perImage;
                }

                unpriced = true;
            }

            return null;
        }

        decimal? Audio()
        {
            if (modal.AudioTokens is { } tokens)
            {
                if (pricing?.AudioPerMillion is { } perMillion)
                {
                    return tokens * perMillion / Million;
                }

                unpriced = true;
            }

            if (modal.AudioSeconds is { } seconds)
            {
                if (pricing?.PricePerSecond is { } perSecond && modal.AudioUnit is RunesvanerUnit.Seconds or RunesvanerUnit.Unknown)
                {
                    return seconds * perSecond;
                }

                unpriced = true;
            }

            return null;
        }

        decimal? Characters()
        {
            if (modal.Characters is not { } characters)
            {
                return null;
            }

            if (pricing?.PricePerCharacter is { } perCharacter)
            {
                return characters * perCharacter;
            }

            unpriced = true;
            return null;
        }

        return (Image(), Audio(), Characters(), unpriced);
    }

    private static decimal TieredInputCost(decimal tokens, PriceEntry entry)
    {
        if (entry.Tiers is not { Count: > 0 })
        {
            return tokens * entry.InputPerMillion / Million;
        }

        var remaining = tokens;
        var previous = 0L;
        var cost = 0m;

        foreach (var tier in entry.Tiers.OrderBy(tier => tier.UpToInputTokens))
        {
            var capacity = tier.UpToInputTokens - previous;
            if (capacity <= 0)
            {
                continue;
            }

            var slice = Math.Min(remaining, capacity);
            cost += slice * tier.InputPerMillion / Million;
            remaining -= slice;
            previous = tier.UpToInputTokens;

            if (remaining <= 0m)
            {
                break;
            }
        }

        if (remaining > 0m)
        {
            cost += remaining * entry.InputPerMillion / Million;
        }

        return cost;
    }

    private static decimal? Round6(decimal? value)
        => value is null ? null : Math.Round(value.Value, 6, MidpointRounding.ToEven);
}