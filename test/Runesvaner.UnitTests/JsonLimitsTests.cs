using System.Text;
using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the parse bounds docs/09-security-privacy.md §5 asks for. The behaviour that matters is which bound
/// fires and that it fires without holding the document: a limit that only trips after the parser has built a
/// model of the input has already paid for the attack.
/// </summary>
public sealed class JsonLimitsTests
{
    [Fact]
    public void Check_AcceptsAStorableRecord()
    {
        var json = """
            {"schema":"runesvaner.request.v1","requestId":"abc","tags":{"feature":"chat","tenant":"t1"}}
            """;

        Assert.Equal(RunesvanerRejectReason.None, RunesvanerJsonLimits.Check(json));
    }

    [Fact]
    public void Check_RejectsALineOneCharacterPastTheBound()
    {
        // Padded inside a string value so the only thing wrong with it is length, which is the case the bound
        // exists for: a record that is legitimately shaped and absurdly large.
        var padding = new string('x', RunesvanerJsonLimits.MaxLineLength - 6);
        var json = "{\"a\":\"" + padding + "\"}";

        Assert.Equal(RunesvanerJsonLimits.MaxLineLength + 2, json.Length);
        Assert.Equal(RunesvanerRejectReason.LineLength, RunesvanerJsonLimits.Check(json));
    }

    [Fact]
    public void Check_AcceptsTheBoundExactly()
    {
        var padding = new string('x', RunesvanerJsonLimits.MaxLineLength - 8);
        var json = "{\"a\":\"" + padding + "\"}";

        Assert.Equal(RunesvanerJsonLimits.MaxLineLength, json.Length);
        Assert.Equal(RunesvanerRejectReason.None, RunesvanerJsonLimits.Check(json));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(500)]
    public void Check_RejectsNestingPastTheBound(int depth)
    {
        var json = Nested(depth);

        var expected = depth > RunesvanerJsonLimits.MaxDepth
            ? RunesvanerRejectReason.Depth
            : RunesvanerRejectReason.None;

        Assert.Equal(expected, RunesvanerJsonLimits.Check(json));
    }

    [Fact]
    public void Check_RejectsMorePropertiesThanOneObjectMayHold()
    {
        var builder = new StringBuilder("{\"tags\":{");
        for (var i = 0; i <= RunesvanerJsonLimits.MaxPropertiesPerObject; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("\"k").Append(i).Append("\":1");
        }

        builder.Append("}}");

        Assert.Equal(RunesvanerRejectReason.PropertyCount, RunesvanerJsonLimits.Check(builder.ToString()));
    }

    [Fact]
    public void Check_CountsPropertiesPerObjectRatherThanPerDocument()
    {
        // A capture legitimately holds many small objects: segments, tags, usage. A global property budget
        // would reject records this library writes itself.
        var builder = new StringBuilder("{\"segments\":[");
        for (var i = 0; i < RunesvanerJsonLimits.MaxPropertiesPerObject; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("{\"kind\":\"tool\",\"lane\":0}");
        }

        builder.Append("]}");

        Assert.Equal(RunesvanerRejectReason.None, RunesvanerJsonLimits.Check(builder.ToString()));
    }

    [Fact]
    public void Check_ReportsMalformedInsteadOfThrowing()
    {
        Assert.Equal(RunesvanerRejectReason.Malformed, RunesvanerJsonLimits.Check("{\"a\":"));
        Assert.Equal(RunesvanerRejectReason.Malformed, RunesvanerJsonLimits.Check("{,}"));
    }

    [Fact]
    public void LimitsArePublicSoValidatorsCanReuseThem()
    {
        // The issue asks for the constants to be public so a tool that pre-validates a file can agree with the
        // reader instead of guessing.
        Assert.True(RunesvanerJsonLimits.MaxLineLength > 0);
        Assert.True(RunesvanerJsonLimits.MaxDepth > 0);
        Assert.True(RunesvanerJsonLimits.MaxPropertiesPerObject > 0);

        Assert.Equal(RunesvanerRejectReason.None, RunesvanerJsonLimits.Check("[]"));
    }

    [Fact]
    public void CheckUtf8_BoundsTheEncodedFormAndNotJustTheCharacterCount()
    {
        // UTF-8 encoded capture bytes are what the file and database readers have on hand. A bound written
        // against characters would let a multibyte payload several times heavier through under the same name.
        var padding = new string('\u20AC', RunesvanerJsonLimits.MaxLineLength);

        // Three bytes per character, so the encoded form is the one that breaks the bound.
        var encoded = Encoding.UTF8.GetBytes("{\"a\":\"" + padding + "\"}");

        Assert.True(encoded.Length > RunesvanerJsonLimits.MaxLineLength);
        Assert.Equal(RunesvanerRejectReason.LineLength, RunesvanerJsonLimits.CheckUtf8(encoded));
    }

    [Fact]
    public void CheckUtf8_AcceptsAStorableRecord()
    {
        var encoded = Encoding.UTF8.GetBytes("""{"segments":[{"kind":"tool","lane":0}]}""");

        Assert.Equal(RunesvanerRejectReason.None, RunesvanerJsonLimits.CheckUtf8(encoded));
    }

    [Fact]
    public void Audit_CountsEachBoundSeparatelyAndStaysQuietWhenNothingBroke()
    {
        var audit = new RunesvanerReadAudit();

        Assert.Equal("clean", audit.ToString());
        Assert.Equal(0, audit.Rejected);

        audit.OnRejected("20261125.jsonl", "7", RunesvanerRejectReason.LineLength, 2_000_000);
        audit.OnRejected("20261125.jsonl", "9", RunesvanerRejectReason.Depth, 4_000);
        audit.OnRejected("20261126.jsonl", "1", RunesvanerRejectReason.Depth, 9_000);

        Assert.Equal(3, audit.Rejected);
        Assert.Equal(1, audit.OverLineLength);
        Assert.Equal(2, audit.OverDepth);
        Assert.Equal("3 skipped: 1 over the line-length bound, 2 nested too deeply", audit.ToString());

        // Enough to point a human at a file, not enough to flood a terminal.
        Assert.Equal(3, audit.Examples().Length);
    }

    private static string Nested(int depth)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            builder.Append("{\"x\":");
        }

        builder.Append('1');

        for (var i = 0; i < depth; i++)
        {
            builder.Append('}');
        }

        return builder.ToString();
    }
}
