using System.Globalization;

namespace Runesvaner.Storage.Jsonl;

/// <summary>
/// Naming and ordering rules for the files a JSONL capture is stored in.
/// </summary>
/// <remarks>
/// A day is one file, <c>20261127.jsonl</c>, plus any rotated parts <c>20261127.2.jsonl</c>,
/// <c>20261127.3.jsonl</c>, and onward. Reading and retention both have to walk those files oldest-first, and a
/// plain ordinal comparison of the names gets that wrong: a dot followed by a digit sorts below the letters of
/// <c>jsonl</c>, so <c>20261127.2.jsonl</c> would come before <c>20261127.jsonl</c>. The order therefore comes from
/// what the name means - day, then part - rather than from its bytes.
/// <para>
/// Parts are also numbered forward from the highest part still present, never reuse a number that retention freed.
/// Reusing one (which a "first name that does not exist yet" search does) silently rearranges history: a newer
/// record lands in a lower-named file than an older one, which puts the newest content first for deletion.
/// </para>
/// </remarks>
internal static class RunesvanerSessionFile
{
    internal const string Extension = ".jsonl";

    /// <summary>Builds the name of a day's first file.</summary>
    internal static string BaseName(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>Builds the file name for a day and part, where part 1 is the day's base file.</summary>
    internal static string Name(DateOnly date, int part)
        => part <= 1
            ? BaseName(date) + Extension
            : $"{BaseName(date)}.{part.ToString(CultureInfo.InvariantCulture)}{Extension}";

    /// <summary>
    /// Reads the day and part a file name stands for.
    /// </summary>
    /// <param name="path">The session file path.</param>
    /// <param name="date">The day the file belongs to.</param>
    /// <param name="part">The part within the day, 1 for the day's base file.</param>
    /// <returns>False when the name is not one this layout produced.</returns>
    internal static bool TryParse(string path, out DateOnly date, out int part)
    {
        var name = Path.GetFileName(path);
        part = 1;

        var trimmed = name.EndsWith(Extension, StringComparison.Ordinal)
            ? name[..^Extension.Length]
            : name;

        // yyyyMMdd, or yyyyMMdd.N once a day has been rotated.
        var separator = trimmed.IndexOf('.', StringComparison.Ordinal);
        var dayText = separator < 0 ? trimmed : trimmed[..separator];

        if (!DateOnly.TryParseExact(
            dayText,
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date))
        {
            return false;
        }

        if (separator < 0)
        {
            return true;
        }

        return int.TryParse(trimmed[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out part)
            && part >= 1;
    }

    /// <summary>
    /// Orders session files the way their content was written: by day, then by part.
    /// </summary>
    /// <param name="paths">The file paths to order.</param>
    /// <returns>The paths in content order; names this layout did not produce sort last, by name.</returns>
    internal static IEnumerable<string> Order(IEnumerable<string> paths)
        => paths
            .Select(path => (Path: path, Parsed: TryParse(path, out var date, out var part), Date: date, Part: part))
            .OrderBy(entry => entry.Parsed)
            .ThenBy(entry => entry.Date)
            .ThenBy(entry => entry.Part)
            .ThenBy(entry => Path.GetFileName(entry.Path), StringComparer.Ordinal)
            .Select(entry => entry.Path);
}
