using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the header allowlist/denylist decision in isolation, because the interesting cases are the ones that
/// must not depend on a wire exchange: a name the operator configured that the denylist forbids, a name that
/// cannot exist on the wire, and a value that must be scrubbed or cut before it is stored
/// (docs/09-security-privacy.md §3.3).
/// </summary>
public sealed class HeaderPolicyTests
{
    [Fact]
    public void NothingIsCapturedUnlessItIsNamed()
    {
        var policy = RunesvanerHeaderPolicy.None;

        Assert.True(policy.IsEmpty);
        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Response, "x-ratelimit-limit"));
        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Request, "anything"));
    }

    [Theory]
    [InlineData(RunesvanerHeaderDirection.Request, "header.request.x-ratelimit-limit")]
    [InlineData(RunesvanerHeaderDirection.Response, "header.response.x-ratelimit-limit")]
    public void AnAllowlistedNameIsTaggedUnderItsDirection(
        RunesvanerHeaderDirection direction,
        string expected)
    {
        var policy = direction == RunesvanerHeaderDirection.Request
            ? new RunesvanerHeaderPolicy(requestHeaders: ["X-RateLimit-Limit"])
            : new RunesvanerHeaderPolicy(responseHeaders: ["X-RateLimit-Limit"]);

        Assert.Equal(expected, policy.TagName(direction, "X-RateLimit-Limit"));

        // The same name on the other side was never allowlisted, so it must not slip through on the strength of
        // the first entry: a request echo is not a provider answer.
        Assert.Null(policy.TagName(
            direction == RunesvanerHeaderDirection.Request
                ? RunesvanerHeaderDirection.Response
                : RunesvanerHeaderDirection.Request,
            "X-RateLimit-Limit"));
    }

    [Fact]
    public void MatchingIgnoresCaseAndSurroundingSpace()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["  X-Request-Id "]);

        Assert.Equal("header.response.x-request-id", policy.TagName(RunesvanerHeaderDirection.Response, "x-REQUEST-id"));
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("authorization")]
    [InlineData("AUTHORIZATION")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("api-key")]
    [InlineData("x-api-key")]
    [InlineData("Proxy-Authorization")]
    [InlineData("x-amz-security-token")]
    [InlineData("x-goog-api-key")]
    public void ADenylistedNameIsRefusedEvenWhenItIsAllowlisted(string name)
    {
        // The point of these cases: the operator asked for it. A policy built by hand, or a configuration that
        // bypassed AddRunesvaner's startup check, must still not put a credential in a capture file (§3.3).
        var policy = new RunesvanerHeaderPolicy(requestHeaders: [name], responseHeaders: [name]);

        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Request, name));
        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Response, name));
    }

    [Theory]
    [InlineData("x ratelimit")]
    [InlineData("x-ratelimit\ngm")]
    [InlineData("x-rate\rlimit")]
    [InlineData("x-rate:limit")]
    [InlineData("")]
    [InlineData(" ")]
    public void ANameThatCannotExistOnTheWireIsRefused(string name)
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: [name]);

        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Response, name));
    }

    [Fact]
    public void ANameOfOnlyTokenCharactersIsAccepted()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["X-RateLimit.Remaining~1"]);

        Assert.Equal(
            "header.response.x-ratelimit.remaining~1",
            policy.TagName(RunesvanerHeaderDirection.Response, "X-RateLimit.Remaining~1"));
    }

    [Fact]
    public void ValuesAreScrubbedBeforeTheyAreStorable()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["X-Debug-Context"]);

        var value = policy.Value("tenant=acme,key=sk-proj-abcdefghijklmnop1234");

        Assert.NotNull(value);
        Assert.DoesNotContain("sk-proj-abcdefghijklmnop1234", value, StringComparison.Ordinal);
        Assert.Contains("tenant=acme", value, StringComparison.Ordinal);
    }

    [Fact]
    public void BearerTokensAreScrubbedLikeAnyOtherCredential()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["X-Upstream-Auth"]);

        var value = policy.Value("Bearer abcdef0123456789");

        Assert.NotNull(value);
        Assert.DoesNotContain("abcdef0123456789", value, StringComparison.Ordinal);
    }

    [Fact]
    public void LongValuesAreCutAtTheBoundAndSaysSo()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["X-Big"], maxValueLength: 16);

        var value = policy.Value(new string('v', 400));

        Assert.NotNull(value);
        Assert.Equal(16 + RunesvanerHeaderPolicy.TruncatedMarker.Length, value!.Length);
        Assert.EndsWith(RunesvanerHeaderPolicy.TruncatedMarker, value, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyAndBlankValuesAreNotStored()
    {
        var policy = new RunesvanerHeaderPolicy(responseHeaders: ["X-None"]);

        Assert.Null(policy.Value(null));
        Assert.Null(policy.Value("   "));
    }

    [Fact]
    public void ACustomRedactorIsHonoured()
    {
        var policy = new RunesvanerHeaderPolicy(
            responseHeaders: ["X-Trace"],
            redactor: new ConstantRedactor("kept-as-is"));

        Assert.Equal("kept-as-is", policy.Value("anything at all"));
    }

    [Fact]
    public void ForbiddenNamesAreReportedRatherThanDroppedQuietly()
    {
        var policy = new RunesvanerHeaderPolicy(
            requestHeaders: ["x-user-agent", "Authorization"],
            responseHeaders: ["set-cookie", "x-ratelimit-remaining"]);

        Assert.Equal(["Authorization", "set-cookie"], policy.FindForbidden().Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AConfigurationThatAsksForNothingReportsNothingForbidden()
    {
        var policy = new RunesvanerHeaderPolicy(requestHeaders: ["x-app-version"]);

        Assert.Empty(policy.FindForbidden());
        Assert.False(policy.IsEmpty);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AbsurdLimitsAreRejectedAtConstruction(int maxValues)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RunesvanerHeaderPolicy(requestHeaders: ["x-a"], maxValues: maxValues));
    }

    [Fact]
    public void OptionsBuildThePolicyTheyDescribe()
    {
        var options = new RunesvanerOptions
        {
            CollectRequestHeaders = ["x-app-trace"],
            CollectResponseHeaders = ["x-ratelimit-remaining"],
            MaxCapturedHeaders = 7,
            MaxHeaderValueLength = 64,
        };

        var policy = options.BuildHeaderPolicy();

        Assert.Equal("header.request.x-app-trace", policy.TagName(RunesvanerHeaderDirection.Request, "x-app-trace"));
        Assert.Equal(
            "header.response.x-ratelimit-remaining",
            policy.TagName(RunesvanerHeaderDirection.Response, "x-ratelimit-remaining"));
        Assert.Equal(7, policy.MaxValues);

        Assert.Equal(
            new string('v', 64) + RunesvanerHeaderPolicy.TruncatedMarker,
            policy.Value(new string('v', 200)));
    }

    [Fact]
    public void DefaultOptionsCaptureNoHeadersAtAll()
    {
        // The acceptance case for the whole feature: an untouched configuration must not start storing headers.
        var policy = new RunesvanerOptions().BuildHeaderPolicy();

        Assert.True(policy.IsEmpty);
        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Response, "authorization"));
        Assert.Null(policy.TagName(RunesvanerHeaderDirection.Request, "user-agent"));
    }

    private sealed class ConstantRedactor(string replacement) : IRunesvanerContentRedactor
    {
        public string Version => "constant";

        public string Redact(string text) => replacement;
    }
}
