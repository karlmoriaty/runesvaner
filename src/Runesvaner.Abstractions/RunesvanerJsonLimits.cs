using System.Text;
using System.Text.Json;

namespace Runesvaner;

/// <summary>Which parse bound kept a stored record from being read.</summary>
public enum RunesvanerRejectReason
{
    /// <summary>The record was within every bound.</summary>
    None,

    /// <summary>The stored line or payload exceeded <see cref="RunesvanerJsonLimits.MaxLineLength"/>.</summary>
    LineLength,

    /// <summary>The JSON nested more deeply than <see cref="RunesvanerJsonLimits.MaxDepth"/>.</summary>
    Depth,

    /// <summary>
    /// Some object in the JSON held more properties than
    /// <see cref="RunesvanerJsonLimits.MaxPropertiesPerObject"/>.
    /// </summary>
    PropertyCount,

    /// <summary>The JSON was not readable at all, as a half-written line from a crashed process is.</summary>
    Malformed
}

/// <summary>
/// Receives the records a read path refused to parse. One bad line must not make a capture unreadable, so the
/// readers skip it - but skipping silently is how an analyst ends up reasoning from a subset they believe is
/// complete, which is why the reason travels with the rejection.
/// </summary>
public interface IRunesvanerReadObserver
{
    /// <summary>Reports one stored record that was not read.</summary>
    /// <param name="source">The file path, or the table name for a stored database payload.</param>
    /// <param name="location">Where in the source: a 1-based line number, or a record key.</param>
    /// <param name="reason">Which bound the record broke.</param>
    /// <param name="length">The stored length in characters when known, otherwise zero.</param>
    void OnRejected(string source, string location, RunesvanerRejectReason reason, int length);
}

/// <summary>
/// The bounds a stored record has to respect to be parsed, from docs/09-security-privacy.md §5 ("Malicious
/// JSONL: limit line size, nesting depth, and field count"). Captures are shared, pasted into issues, and
/// attached to bug reports, so the read path treats its input as untrusted.
/// </summary>
/// <remarks>
/// The numbers are set well above what Runesvaner writes, not at it: a record serializes to a few kilobytes
/// because content fields are bounded by <see cref="RunesvanerContentPolicy.MaxCharacters"/>, nests about four
/// levels, and carries a couple of dozen properties plus whatever tags the application added. A bound that a
/// legitimate capture can hit is a bound that trains users to ignore the rejection, so each of these is at
/// least two orders of magnitude above the real shape while still being small enough that the parser cannot be
/// driven to exhaustion by one file.
/// </remarks>
public static class RunesvanerJsonLimits
{
    /// <summary>Gets the maximum number of characters in one stored record (one JSONL line, one payload).</summary>
    public const int MaxLineLength = 1_048_576;

    /// <summary>Gets the maximum JSON nesting depth of one stored record.</summary>
    public const int MaxDepth = 64;

    /// <summary>Gets the maximum number of properties in any one JSON object of a stored record.</summary>
    public const int MaxPropertiesPerObject = 1_024;

    /// <summary>
    /// Checks one serialized record against the three bounds, without building a document model.
    /// </summary>
    /// <param name="json">One JSONL line or one stored payload.</param>
    /// <returns>
    /// <see cref="RunesvanerRejectReason.None"/> when the record is within bounds; otherwise the first bound it
    /// breaks. <see cref="RunesvanerRejectReason.Malformed"/> is reported for JSON that cannot be tokenized,
    /// which the callers also handle by skipping the record.
    /// </returns>
    public static RunesvanerRejectReason Check(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        if (json.Length > MaxLineLength)
        {
            return RunesvanerRejectReason.LineLength;
        }

        return CheckUtf8(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Checks one serialized record held as UTF-8 bytes, for read paths that already have the encoded form.
    /// </summary>
    /// <param name="utf8Json">One JSONL line or one stored payload, encoded.</param>
    /// <returns>The same verdict as <see cref="Check(string)"/>.</returns>
    public static RunesvanerRejectReason CheckUtf8(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length > MaxLineLength)
        {
            return RunesvanerRejectReason.LineLength;
        }

        // A forward reader over a span costs a token walk and no document model. The reader's own depth limit is
        // one above ours so that this method, rather than an exception, is what reports the bound that broke -
        // and neither path recurses into the nesting, which is the point: a deep document has to be refused
        // before anything walks it with a stack.
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            MaxDepth = MaxDepth + 1,
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        });

        var properties = new int[MaxDepth + 2];

        try
        {
            while (reader.Read())
            {
                var depth = reader.CurrentDepth;

                if (depth > MaxDepth)
                {
                    return RunesvanerRejectReason.Depth;
                }

                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        // The object's own property names arrive one level deeper, so its counter lives at its
                        // own depth and starts fresh here.
                        properties[depth] = 0;
                        break;

                    case JsonTokenType.PropertyName when depth > 0:
                        var owner = depth - 1;
                        if (owner < properties.Length && ++properties[owner] > MaxPropertiesPerObject)
                        {
                            return RunesvanerRejectReason.PropertyCount;
                        }

                        break;
                }
            }
        }
        catch (JsonException)
        {
            return RunesvanerRejectReason.Malformed;
        }

        return RunesvanerRejectReason.None;
    }
}

/// <summary>
/// Counts the records a read refused to parse, grouped by the bound each one broke. The readers skip bad
/// records so one crafted line does not hide a whole capture; this is how the caller says out loud that it
/// skipped something, which is the difference between a partial answer and a wrong one.
/// </summary>
public sealed class RunesvanerReadAudit : IRunesvanerReadObserver
{
    private readonly List<string> _examples = [];
    private int _total;
    private int _lineLength;
    private int _depth;
    private int _propertyCount;
    private int _malformed;

    /// <summary>Gets how many records were skipped.</summary>
    public int Rejected => Volatile.Read(ref _total);

    /// <summary>Gets how many broke the line-length bound.</summary>
    public int OverLineLength => Volatile.Read(ref _lineLength);

    /// <summary>Gets how many nested too deeply.</summary>
    public int OverDepth => Volatile.Read(ref _depth);

    /// <summary>Gets how many carried an object with too many properties.</summary>
    public int OverPropertyCount => Volatile.Read(ref _propertyCount);

    /// <summary>Gets how many could not be tokenized.</summary>
    public int Malformed => Volatile.Read(ref _malformed);

    /// <inheritdoc />
    public void OnRejected(string source, string location, RunesvanerRejectReason reason, int length)
    {
        switch (reason)
        {
            case RunesvanerRejectReason.LineLength:
                Interlocked.Increment(ref _lineLength);
                break;
            case RunesvanerRejectReason.Depth:
                Interlocked.Increment(ref _depth);
                break;
            case RunesvanerRejectReason.PropertyCount:
                Interlocked.Increment(ref _propertyCount);
                break;
            case RunesvanerRejectReason.Malformed:
                Interlocked.Increment(ref _malformed);
                break;
            default:
                return;
        }

        Interlocked.Increment(ref _total);

        lock (_examples)
        {
            // The first few are what a human checks by hand; the counts carry the rest.
            if (_examples.Count < 3)
            {
                _examples.Add($"{source}:{location} ({reason}, {length} characters)");
            }
        }
    }

    /// <summary>
    /// Renders the summary a diagnostic command prints: nothing when the capture was clean, so a quiet read
    /// stays quiet.
    /// </summary>
    public override string ToString()
    {
        if (_total == 0)
        {
            return "clean";
        }

        var parts = new List<string>();

        Add(parts, _lineLength, "over the line-length bound");
        Add(parts, _depth, "nested too deeply");
        Add(parts, _propertyCount, "with too many properties");
        Add(parts, _malformed, "not parseable");

        return $"{_total} skipped: {string.Join(", ", parts)}";
    }

    /// <summary>Gets up to three example rejections, for a command that wants to point at a file.</summary>
    public string[] Examples()
    {
        lock (_examples)
        {
            return [.. _examples];
        }
    }

    private static void Add(List<string> parts, int count, string label)
    {
        if (count > 0)
        {
            parts.Add($"{count} {label}");
        }
    }
}
