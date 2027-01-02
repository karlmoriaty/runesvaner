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
    /// <summary>Appends between retention passes, matching the SQLite backend's cadence.</summary>
    private const int PruneInterval = 64;

    /// <summary>Share of the size budget a day's active file may hold before the day is split.</summary>
    private const int RotationBudgetDivisor = 4;
    private const long MinRotationBytes = 1024;

    private int _appendsSincePrune;
    private string? _currentPath;

    /// <summary>
    /// The file the most recent record was written to. Retention leaves it alone even after the active file has
    /// moved on, because rotation can put an empty file in front of it and a size pass that deletes both would
    /// leave nothing at all - the newest record is as much "the active session" as the file handle is.
    /// </summary>
    private string? _lastWrittenPath;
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

        // A process that restarts before midnight used to keep every expired day on disk until the first write
        // of a new date happened to roll the filename over - which a short-lived capture might never reach.
        // Retention is due whenever a store opens an existing directory, not only when the date changes.
        lock (_gate)
        {
            // Seed the date before pruning: the cutoff is computed from it, and the default DateOnly would throw
            // instead of expiring anything for a store that has not written yet.
            _currentDate = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
            Prune(currentPath: null);
        }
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
            _lastWrittenPath = path;

            RotateIfNeeded(path);

            if (++_appendsSincePrune >= PruneInterval)
            {
                _appendsSincePrune = 0;
                Prune(_currentPath);
            }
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

        foreach (var file in RunesvanerSessionFile.Order(Directory.EnumerateFiles(sessions, "*" + RunesvanerSessionFile.Extension)))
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

    /// <summary>Applies the configured retention window and size budget to the day files immediately.</summary>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>A task that completes once expired files are gone and the budget is enforced.</returns>
    public ValueTask PruneAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Prune(_currentPath);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Moves the active file to the next part of the same day once it holds its share of the size budget.
    /// </summary>
    /// <param name="path">The file just appended to.</param>
    /// <remarks>
    /// The suffix is a letter rather than a number, because ordinal ordering has to stay chronological and digits
    /// sort *below* the letters of "jsonl": `20261127.2.jsonl` would be read before `20261127.jsonl`, replaying a
    /// day out of order. `b` through `i` sort above the base name and below the next day's name.
    /// <para>
    /// The share is a quarter of the budget rather than all of it, because that leaves several whole files for
    /// retention to remove from an oversized day. Without the split a busy day is one unsplittable object that
    /// AC-051 forbids deleting, and the configured ceiling simply does not hold.
    /// </para>
    /// </remarks>
    private void RotateIfNeeded(string path)
    {
        if (_maxStorageBytes <= 0)
        {
            return;
        }

        if (Length(path) < Math.Max(MinRotationBytes, _maxStorageBytes / RotationBudgetDivisor))
        {
            return;
        }

        // Number the new part above every part of this day that still exists. Searching for the first name that
        // is free instead would reuse a number retention has just freed, and since ordering follows the part
        // number, that puts newer content in an older slot - which is how a first attempt at this ended up with
        // the day's newest record in 20261127c.jsonl while its older records sat in ...d and ...e, and size
        // retention then deleted the wrong end of the day.
        var nextPart = 2;

        foreach (var existing in EnumerateSessionFiles())
        {
            if (RunesvanerSessionFile.TryParse(existing, out var day, out var part)
                && day == _currentDate
                && part >= nextPart)
            {
                nextPart = part + 1;
            }
        }

        // No cap on the part number. A cap would concentrate everything after it into the active file, which
        // AC-051 keeps from being deleted, and the budget would stop holding again - measured at 827 KB in one
        // part against a 16 KB budget when the spread was capped at ten.
        var candidate = Path.Combine(_sessionsDirectory, RunesvanerSessionFile.Name(_currentDate, nextPart));

        _currentPath = candidate;
        _appendsSincePrune = 0;

        // The file just rotated out of is no longer the active one, so this pass may delete it and bring the
        // capture back inside the budget at once.
        Prune(candidate);
    }

    private void Prune(string? currentPath)
    {
        if (_retentionDays <= 0 && _maxStorageBytes <= 0)
        {
            return;
        }

        var files = RunesvanerSessionFile.Order(EnumerateSessionFiles()).ToArray();

        if (_retentionDays > 0)
        {
            var cutoff = _currentDate.AddDays(-_retentionDays);

            foreach (var file in files)
            {
                if (IsExpired(file, cutoff) && !string.Equals(file, currentPath, StringComparison.Ordinal))
                {
                    TryDelete(file);
                }
            }
        }

        if (_maxStorageBytes <= 0)
        {
            return;
        }

        var total = files.Sum(Length);

        foreach (var file in files)
        {
            if (total <= _maxStorageBytes)
            {
                break;
            }

            if (string.Equals(file, currentPath, StringComparison.Ordinal)
                || string.Equals(file, _lastWrittenPath, StringComparison.Ordinal))
            {
                continue;
            }

            var length = Length(file);
            if (TryDelete(file))
            {
                total -= length;
            }
        }

        // The active file is left alone even when it is what puts the capture over budget, because
        // docs/03-prd.md AC-051 asks for exactly that: "the oldest sessions are deleted and the currently active
        // session is not deleted". Reachability comes from rotation instead.
    }

    /// <summary>
    /// Reports whether a day file is past the retention window, falling back to its write time when the name is
    /// not a date this store produced.
    /// </summary>
    /// <remarks>
    /// A file whose name cannot be parsed used to be invisible to retention forever, leaving a capture that could
    /// not be emptied by any amount of configured expiry. Its timestamp is the only age signal available.
    /// </remarks>
    private bool IsExpired(string file, DateOnly cutoff)
    {
        if (TryParseDate(file, out var date))
        {
            return date < cutoff;
        }

        try
        {
            return DateOnly.FromDateTime(new FileInfo(file).LastWriteTimeUtc) < cutoff;
        }
        catch (IOException)
        {
            return false;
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
        => RunesvanerSessionFile.TryParse(path, out date, out _);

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