using System.Globalization;
using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers turning provider quota headers into a record reading. The shapes here are the ones the real
/// responses use, taken from issue #21: OpenAI splits quota by request and token, writes reset times as interval
/// text, and Anthropic returns an absolute reset instant plus claim fields that are not numbers at all (see also
/// docs/06-observability-model.md §8 on tiers that are not modeled).
/// </summary>
public sealed class RateLimitParsingTests
{
    [Fact]
    public void OpenAIStyleHeadersBecomeStructuredFields()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-requests", "500"),
            Pair("x-ratelimit-remaining-requests", "307"),
            Pair("x-ratelimit-limit-tokens", "200000"),
            Pair("x-ratelimit-remaining-tokens", "144000"),
            Pair("retry-after", "2"),
        ]);

        Assert.NotNull(limit);
        Assert.Equal(4, limit!.Fields.Count);
        Assert.True(limit.HasValues);
        Assert.False(limit.Throttled);

        var requests = limit.Fields.Single(entry => entry.Name == "x-ratelimit-remaining-requests");
        Assert.Equal(307L, requests.Numeric);
        Assert.Null(requests.Duration);
        Assert.Null(requests.Text);
    }

    [Fact]
    public void EachTierKeepsItsOwnNumbers()
    {
        // A single limit/remaining pair cannot describe a response that carries two tiers: folding them would
        // report an allowance that belongs to neither window.
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-requests", "500"),
            Pair("x-ratelimit-remaining-requests", "307"),
            Pair("x-ratelimit-limit-tokens", "200000"),
            Pair("x-ratelimit-remaining-tokens", "144000"),
        ]);

        Assert.NotNull(limit);
        Assert.Equal(
            [
                ("x-ratelimit-limit-requests", 500L),
                ("x-ratelimit-remaining-requests", 307L),
                ("x-ratelimit-limit-tokens", 200000L),
                ("x-ratelimit-remaining-tokens", 144000L),
            ],
            limit!.Fields.Select(entry => (entry.Name, Numeric: entry.Numeric ?? -1L)).ToArray());
    }

    [Fact]
    public void ATierIsPairedWithItsOwnRemainingValue()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-tokens", "200000"),
            Pair("x-ratelimit-remaining-tokens", "100000"),
            Pair("x-ratelimit-limit-requests", "500"),
            Pair("x-ratelimit-remaining-requests", "250"),
        ]);

        Assert.NotNull(limit);
        Assert.True(limit!.TryRemainingFraction(out var fraction, out var tier));

        Assert.Equal("x-ratelimit-remaining-tokens", tier);
        Assert.Equal(0.5, fraction!.Value, 6);
    }

    [Fact]
    public void ALimitDoesNotBorrowAnotherTiersRemainingValue()
    {
        // Suffix matching alone would happily pair -limit-tokens with -remaining-requests, producing a ratio
        // between two different windows.
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-tokens", "200000"),
            Pair("x-ratelimit-remaining-requests", "2"),
        ]);

        Assert.NotNull(limit);
        Assert.False(limit!.TryRemainingFraction(out _, out _));
    }

    [Fact]
    public void IntervalTextIsUnderstoodAsADuration()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-reset-requests", "2.4s"),
            Pair("x-ratelimit-reset-token", "2m40s"),
            Pair("x-ratelimit-reset-day", "1h"),
        ]);

        Assert.NotNull(limit);

        Assert.Equal(
            TimeSpan.FromSeconds(2.4),
            limit!.Fields.Single(entry => entry.Name == "x-ratelimit-reset-requests").Duration);
        Assert.Equal(
            TimeSpan.FromSeconds(160),
            limit.Fields.Single(entry => entry.Name == "x-ratelimit-reset-token").Duration);
        Assert.Equal(
            TimeSpan.FromHours(1),
            limit.Fields.Single(entry => entry.Name == "x-ratelimit-reset-day").Duration);
    }

    [Fact]
    public void PlainNumericResetsAreReadAsSeconds()
    {
        var limit = RunesvanerRateLimit.FromHeaders([Pair("x-ratelimit-reset-requests", "90")]);

        Assert.NotNull(limit);
        Assert.Equal(90L, limit!.Fields[0].Numeric);
        Assert.Equal(TimeSpan.FromSeconds(90), limit.Fields[0].Duration);
    }

    [Fact]
    public void AnIsoDeadlineBecomesTheDistanceFromNow()
    {
        var later = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture);

        var limit = RunesvanerRateLimit.FromHeaders([Pair("anthropic-ratelimit-input-tokens-reset", later)]);

        Assert.NotNull(limit);

        var entry = Assert.Single(limit!.Fields);

        Assert.NotNull(entry.Duration);
        Assert.InRange(entry.Duration!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6));

        // The instant itself is kept: a distance goes stale against the record's own clock, and the deadline is
        // what a reader wants to confirm.
        Assert.Equal(later, entry.Text);
    }

    [Fact]
    public void APastDeadlineIsClampedInsteadOfNegative()
    {
        var past = DateTimeOffset.UtcNow.AddMinutes(-30).ToString("O", CultureInfo.InvariantCulture);

        var limit = RunesvanerRateLimit.FromHeaders([Pair("anthropic-ratelimit-output-tokens-reset", past)]);

        Assert.NotNull(limit);
        Assert.Equal(TimeSpan.Zero, limit!.Fields[0].Duration);
    }

    [Fact]
    public void RetryAfterAcceptsBothDefinedForms()
    {
        var delay = RunesvanerRateLimit.FromHeaders([Pair("Retry-After", "7")]);
        Assert.Equal(TimeSpan.FromSeconds(7), delay!.RetryAfter);

        var date = RunesvanerRateLimit.FromHeaders(
            [Pair("Retry-After", DateTimeOffset.UtcNow.AddSeconds(20).ToString("R", CultureInfo.InvariantCulture))]);

        Assert.NotNull(date!.RetryAfter);
        Assert.InRange(date.RetryAfter!.Value, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40));
    }

    [Fact]
    public void NonNumericClaimFieldsStayVisibleAsText()
    {
        // Anthropic returns claim category strings rather than numbers when the caller is outside its trust
        // boundary. They are the reason a call was rejected, so dropping them because they are not ints would
        // throw away the only explanatory field in the response.
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("anthropic-ratelimit-unified", "rejected"),
            Pair("anthropic-ratelimit-unified-representative-claim", "storm"),
            Pair("anthropic-ratelimit-unified-overage-status", "allowed_warning"),
            Pair("anthropic-ratelimit-input-tokens-limit", "40000"),
        ]);

        Assert.NotNull(limit);

        Assert.Equal(
            "rejected",
            limit!.Fields.Single(entry => entry.Name == "anthropic-ratelimit-unified").Text);
        Assert.Equal(
            "storm",
            limit.Fields.Single(entry => entry.Name.EndsWith("representative-claim", StringComparison.Ordinal)).Text);
        AssertClaimIsNotANumber(limit, "anthropic-ratelimit-unified");
    }

    [Fact]
    public void ZeroRemainingIsReportedAsThrottled()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-requests", "500"),
            Pair("x-ratelimit-remaining-requests", "0"),
        ]);

        Assert.NotNull(limit);
        Assert.True(limit!.Throttled);
    }

    [Fact]
    public void AZeroOnAnUnrelatedFieldIsNotThrottling()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-requests", "0"),
            Pair("x-ratelimit-remaining-requests", "5"),
        ]);

        Assert.NotNull(limit);
        Assert.False(limit!.Throttled);
    }

    [Fact]
    public void UnrelatedHeadersAreIgnoredEntirely()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("content-type", "application/json"),
            Pair("x-request-id", "abc123"),
            Pair("server", "envoy"),
        ]);

        Assert.Null(limit);
    }

    [Fact]
    public void EmptyValuesDoNotProduceFields()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("x-ratelimit-limit-requests", null),
            Pair("x-ratelimit-remaining-requests", "   "),
        ]);

        Assert.Null(limit);
    }

    [Fact]
    public void NamesMatchWithoutCareForCase()
    {
        var limit = RunesvanerRateLimit.FromHeaders(
        [
            Pair("X-RateLimit-Limit-Tokens", "1000"),
            Pair("X-RateLimit-Remaining-Tokens", "999"),
        ]);

        Assert.NotNull(limit);
        Assert.Equal(2, limit!.Fields.Count);
        Assert.All(limit.Fields, entry => Assert.StartsWith("x-ratelimit", entry.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnreadableValueIsKeptRatherThanInvented()
    {
        var limit = RunesvanerRateLimit.FromHeaders([Pair("x-ratelimit-policy", "500/5m;w=900")]);

        Assert.NotNull(limit);

        var entry = Assert.Single(limit!.Fields);

        Assert.Null(entry.Numeric);
        Assert.Null(entry.Duration);
        Assert.Equal("500/5m;w=900", entry.Text);
        Assert.False(limit.HasValues);
    }

    [Fact]
    public void OnlyRetryAfterCountsAsEvidence()
    {
        var limit = RunesvanerRateLimit.FromHeaders([Pair("retry-after", "120")]);

        Assert.NotNull(limit);
        Assert.Empty(limit!.Fields);
        Assert.True(limit.HasValues);
        Assert.Equal(TimeSpan.FromMinutes(2), limit.RetryAfter);
    }

    private static void AssertClaimIsNotANumber(RunesvanerRateLimit limit, string name)
    {
        // The claim fields must not be read as numbers, because "rejected" coerced to a value would be a fiction.
        var entry = limit.Fields.Single(candidate => candidate.Name == name);
        Assert.Null(entry.Numeric);
        Assert.Null(entry.Duration);
    }

    private static KeyValuePair<string, string?> Pair(string name, string? value)
        => new(name, value);
}
