using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Runesvaner.Storage.Jsonl;

/// <summary>JSON Lines storage with retention and owner-only permissions.</summary>
public sealed class JsonlRunesvanerStore : IRunesvanerStore
{
    private readonly string _directory;
    private readonly string _sessionsDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly HashSet<string> _restricted = new(StringComparer.Ordinal);
    private readonly int _retentionDays;
    private readonly long _maxStorageBytes;
    private string? _currentPath;
    private DateOnly _currentDate;

    /// <summary>Creates a JSON Lines store under the supplied directory.</summary>
    public JsonlRunesvanerStore(
        string directory,
        TimeProvider? timeProvider = null,
        RunesvanerOptions? options = null)
    {
        // Validated before anything is created or tightened: this constructor writes into the directory and
        // restricts its permissions, so an unexamined configured path is the dangerous case (docs/09 §5).
        _directory = RunesvanerDataPath.Validate(directory, nameof(RunesvanerOptions.StoragePath));
        _sessionsDirectory = Path.Combine(_directory, "sessions");
        _timeProvider = timeProvider ?? TimeProvider.System;
        _retentionDays = options?.RetentionDays ?? 0;
        _maxStorageBytes = options?.MaxStorageBytes ?? 0;

        Directory.CreateDirectory(_sessionsDirectory);
        RunesvanerFileSecurity.RestrictDirectory(_directory);
        RunesvanerFileSecurity.RestrictDirectory(_sessionsDirectory);
    }

    /// <summary>Appends one record to the current daily JSONL file.</summary>
    public ValueTask WriteAsync(RunesvanerRequestRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = JsonSerializer.Serialize(record, RunesvanerJsonContext.Default.RunesvanerRequestRecord);

        lock (_gate)
        {
            var path = GetCurrentPath();
            File.AppendAllText(path, line + Environment.NewLine);
            RestrictOnce(path);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>No-op flush; JSONL writes are synchronous.</summary>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <summary>Reads all JSONL records from a data directory.</summary>
    /// <param name="directory">The capture root, whose <c>sessions</c> subdirectory holds the files.</param>
    public static IEnumerable<RunesvanerRequestRecord> ReadAll(string directory)
        => ReadAll(directory, observer: null);

    /// <summary>
    /// Reads all JSONL records, reporting the ones it refused to parse.
    /// </summary>
    /// <param name="directory">The capture root, whose <c>sessions</c> subdirectory holds the files.</param>
    /// <param name="observer">Receives each skipped record and why; null skips in silence.</param>
    /// <remarks>
    /// A capture is shared, pasted into issues, and attached to bug reports, so this path treats its own input
    /// as untrusted (docs/09-security-privacy.md §5). One unusable record is skipped rather than making the
    /// directory unreadable, and the reason is reported because a reader that silently returns a subset is
    /// worse than one that fails.
    /// </remarks>
    public static IEnumerable<RunesvanerRequestRecord> ReadAll(
        string directory,
        IRunesvanerReadObserver? observer)
    {
        var sessions = Path.Combine(Path.GetFullPath(directory), "sessions");
        if (!Directory.Exists(sessions))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(sessions, "*.jsonl").OrderBy(path => path, StringComparer.Ordinal))
        {
            var number = 0;

            foreach (var line in ReadLines(file))
            {
                number++;

                if (line is null)
                {
                    // ReadLines reports an over-long line as a null entry rather than handing back the string it
                    // was asked to refuse.
                    observer?.OnRejected(file, number.ToString(CultureInfo.InvariantCulture),
                        RunesvanerRejectReason.LineLength, RunesvanerJsonLimits.MaxLineLength + 1);
                    continue;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                var record = ParseLine(file, number, line, observer);

                if (record is not null)
                {
                    yield return record;
                }
            }
        }
    }

    /// <summary>
    /// Reads a file one line at a time, refusing to assemble a line longer than the bound. The length check has
    /// to happen here rather than on the finished string: a capture whose first line is two gigabytes of no
    /// whitespace has to be rejected without ever holding those two gigabytes.
    /// </summary>
    private static IEnumerable<string?> ReadLines(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[16 * 1024];
        var line = new StringBuilder();
        var overLimit = false;
        var sawCharacter = false;

        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];

                if (c == '\n')
                {
                    if (overLimit)
                    {
                        yield return null;
                    }
                    else
                    {
                        yield return sawCharacter ? line.ToString() : string.Empty;
                    }

                    line.Clear();
                    overLimit = false;
                    sawCharacter = false;
                    continue;
                }

                if (c == '\r')
                {
                    // Carriage return is not treated as a terminator on its own, so CRLF and LF both arrive as
                    // one line.
                    continue;
                }

                if (!overLimit)
                {
                    if (!char.IsWhiteSpace(c))
                    {
                        sawCharacter = true;
                    }

                    if (line.Length >= RunesvanerJsonLimits.MaxLineLength)
                    {
                        overLimit = true;
                        line.Clear();
                        continue;
                    }

                    line.Append(c);
                }
            }
        }

        if (overLimit)
        {
            yield return null;
        }
        else if (sawCharacter)
        {
            yield return line.ToString();
        }
    }

    private static RunesvanerRequestRecord? ParseLine(
        string file,
        int number,
        string line,
        IRunesvanerReadObserver? observer)
    {
        var reason = RunesvanerJsonLimits.Check(line);
        if (reason != RunesvanerRejectReason.None)
        {
            observer?.OnRejected(file, number.ToString(CultureInfo.InvariantCulture), reason, line.Length);
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(line, RunesvanerJsonContext.Default.RunesvanerRequestRecord);
        }
        catch (JsonException)
        {
            // A partially written line from a crashed process stays skippable; the reason is still reported so
            // the truncation is visible instead of just missing.
            observer?.OnRejected(
                file,
                number.ToString(CultureInfo.InvariantCulture),
                RunesvanerRejectReason.Malformed,
                line.Length);
            return null;
        }
    }

    private string GetCurrentPath()
    {
        var now = _timeProvider.GetUtcNow();
        var date = DateOnly.FromDateTime(now.UtcDateTime);

        if (_currentPath is null || _currentDate != date)
        {
            _currentDate = date;
            _currentPath = Path.Combine(_sessionsDirectory, $"{date:yyyyMMdd}.jsonl");
            Prune(_currentPath);
        }

        return _currentPath;
    }

    private void Prune(string currentPath)
    {
        if (_retentionDays <= 0 && _maxStorageBytes <= 0)
        {
            return;
        }

        if (_retentionDays > 0)
        {
            var cutoff = _currentDate.AddDays(-_retentionDays);

            foreach (var file in EnumerateSessionFiles())
            {
                if (TryParseDate(file, out var date) && date < cutoff)
                {
                    TryDelete(file);
                }
            }
        }

        if (_maxStorageBytes <= 0)
        {
            return;
        }

        var files = EnumerateSessionFiles()
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var total = files.Sum(Length);

        foreach (var file in files)
        {
            if (total <= _maxStorageBytes)
            {
                break;
            }

            if (string.Equals(file, currentPath, StringComparison.Ordinal))
            {
                continue;
            }

            var length = Length(file);
            if (TryDelete(file))
            {
                total -= length;
            }
        }
    }

    private void RestrictOnce(string path)
    {
        if (_restricted.Add(path))
        {
            RunesvanerFileSecurity.RestrictFile(path);
        }
    }

    private string[] EnumerateSessionFiles()
        => Directory.EnumerateFiles(_sessionsDirectory, "*.jsonl").ToArray();

    private static bool TryParseDate(string path, out DateOnly date)
        => DateOnly.TryParseExact(
            Path.GetFileNameWithoutExtension(path),
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);

    private static long Length(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}