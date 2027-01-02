using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

public sealed class RetentionTests
{
    [Fact]
    public async Task Jsonl_DeletesFilesOlderThanRetentionWindow()
    {
        var directory = CreateDirectory();
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);
        var oldFile = Path.Combine(sessions, "20260101.jsonl");
        File.WriteAllText(oldFile, "old");

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { RetentionDays = 5 });

        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(Path.Combine(sessions, "20261127.jsonl")));
    }

    [Fact]
    public async Task Jsonl_DeletesOldestFilesWhenSizeExceeded()
    {
        var directory = CreateDirectory();
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);
        var oldFile = Path.Combine(sessions, "20260101.jsonl");
        File.WriteAllText(oldFile, "older-content-that-exceeds-the-budget");

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { MaxStorageBytes = 1 });

        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(oldFile));
    }

    [Fact]
    public async Task Sqlite_DeletesRowsOlderThanRetentionWindow()
    {
        var path = Path.Combine(CreateDirectory(), "retention.db");

        var now = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
        using var store = new SqliteRunesvanerStore(
            path,
            new RunesvanerOptions { RetentionDays = 5 },
            timeProvider: new FixedTimeProvider(now));

        await store.WriteAsync(
            CreateRecord(0, now.AddDays(-10)),
            TestContext.Current.CancellationToken);
        await store.WriteAsync(
            CreateRecord(1, now),
            TestContext.Current.CancellationToken);

        await store.PruneAsync(TestContext.Current.CancellationToken);

        var records = await store.ReadRequestsAsync(
            null,
            10,
            TestContext.Current.CancellationToken);

        var record = Assert.Single(records);
        Assert.Equal("model-1", record.RequestModel);
    }

    [Fact]
    public async Task StoresRestrictPermissionsToOwnerOnUnix()
    {
        var directory = CreateDirectory();
        var sessionFile = Path.Combine(directory, "sessions", "20261127.jsonl");

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)));
        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);

        if (OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(sessionFile));
            return;
        }

        Assert.Equal(
            RunesvanerFileSecurity.OwnerDirectoryMode,
            File.GetUnixFileMode(Path.Combine(directory, "sessions")));
        Assert.Equal(
            RunesvanerFileSecurity.OwnerFileMode,
            File.GetUnixFileMode(sessionFile));
    }

    // The size budget used to be judged by the length of the database file, which SQLite does not shrink when
    // rows are deleted. A capture over the limit therefore failed the same test on every pass and lost another
    // slice of itself each time: measured behaviour was 200 records falling 153, 138, 125, 113, 102, 92 while the
    // file stayed at 824 KB against a 64 KB budget. These tests pin the properties the old behaviour violated.
    [Fact]
    public async Task Sqlite_SizePruneConvergesInsteadOfDeletingForever()
    {
        var path = Path.Combine(CreateDirectory(), "size.db");
        var budget = 64 * 1024L;

        using (var store = new SqliteRunesvanerStore(path, new RunesvanerOptions { MaxStorageBytes = budget }))
        {
            for (var i = 0; i < 200; i++)
            {
                await store.WriteAsync(CreatePaddedRecord(i), TestContext.Current.CancellationToken);
            }

            await store.PruneAsync(TestContext.Current.CancellationToken);
            var afterFirst = await CountAsync(store);

            for (var pass = 0; pass < 4; pass++)
            {
                await store.PruneAsync(TestContext.Current.CancellationToken);

                // Convergence: once the budget is met, later passes must not take anything.
                Assert.Equal(afterFirst, await CountAsync(store));
            }

            Assert.True(
                afterFirst > 1,
                $"a size prune stops at the budget, not at the end of the capture (kept {afterFirst})");

            // The budget is about content, and content kept must genuinely fit inside it.
            var content = await store.ReadRequestsAsync(null, 10_000, TestContext.Current.CancellationToken);
            var contentBytes = content.Sum(RecordBytes);
            Assert.True(
                contentBytes <= budget,
                $"kept records hold {contentBytes} bytes against a budget of {budget}");
        }
    }

    [Fact]
    public async Task Sqlite_SizePruneKeepsTheNewestRecords()
    {
        var path = Path.Combine(CreateDirectory(), "newest.db");

        using var store = new SqliteRunesvanerStore(path, new RunesvanerOptions { MaxStorageBytes = 24 * 1024 });

        for (var i = 0; i < 120; i++)
        {
            await store.WriteAsync(CreatePaddedRecord(i), TestContext.Current.CancellationToken);
        }

        await store.PruneAsync(TestContext.Current.CancellationToken);

        var kept = await store.ReadRequestsAsync(null, 10_000, TestContext.Current.CancellationToken);
        Assert.NotEmpty(kept);

        // The padded records get older as their index grows, so the newest capture content is keep-0.
        Assert.Contains("keep-0", kept.Select(record => record.RequestId));
        Assert.DoesNotContain("keep-119", kept.Select(record => record.RequestId));
    }

    [Fact]
    public async Task Sqlite_LegacyCaptureIsConvertedSoTheFileShrinks()
    {
        var path = Path.Combine(CreateDirectory(), "legacy.db");

        using (var store = new SqliteRunesvanerStore(path, new RunesvanerOptions()))
        {
            for (var i = 0; i < 140; i++)
            {
                await store.WriteAsync(CreatePaddedRecord(i), TestContext.Current.CancellationToken);
            }
        }

        // Put the file back into the state a capture written before this change would have been left in: tables
        // present, vacuum mode none, so pages freed by a delete cannot leave the file.
        using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            raw.Open();
            using var setup = raw.CreateCommand();
            setup.CommandText = "PRAGMA auto_vacuum = NONE; VACUUM;";
            setup.ExecuteNonQuery();
        }

        var grown = new FileInfo(path).Length;

        using (var store = new SqliteRunesvanerStore(path, new RunesvanerOptions { MaxStorageBytes = 32 * 1024 }))
        {
            await store.PruneAsync(TestContext.Current.CancellationToken);
            await store.PruneAsync(TestContext.Current.CancellationToken);
        }

        var trimmed = new FileInfo(path).Length;
        Assert.True(
            trimmed < grown,
            $"a capture trimmed to a 32 KB budget must not stay at its high-water size ({grown} -> {trimmed})");
    }

    // Time and size retention used to run only when the day-rollover changed the filename, so the promise held for
    // a process that happened to be alive at midnight and for nobody else. Retention is now due when a store opens
    // an existing directory and periodically as it is written.
    [Fact]
    public async Task Jsonl_RetentionRunsWhenTheStoreOpens()
    {
        var directory = CreateDirectory();
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);
        var oldFile = Path.Combine(sessions, "20260101.jsonl");
        File.WriteAllText(oldFile, "expired");

        new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { RetentionDays = 5 });

        Assert.False(File.Exists(oldFile));
    }

    [Fact]
    public async Task Jsonl_RetentionRunsWhileWritingToOneDay()
    {
        var directory = CreateDirectory();
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { RetentionDays = 5, MaxStorageBytes = 1024 * 1024 });

        // One write first, so neither opening the store nor the very first write can be credited with the pass
        // being tested here.
        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);

        var oldFile = Path.Combine(sessions, "20260101.jsonl");
        File.WriteAllText(oldFile, "expired");

        // Writes on the same fixed date can never roll the filename over, so the only thing that can expire this
        // file is a pass driven by the append count.
        for (var i = 0; i < 70; i++)
        {
            await store.WriteAsync(CreatePaddedRecord(i, newestFirst: false), TestContext.Current.CancellationToken);
        }

        Assert.False(File.Exists(oldFile));
    }

    // A single busy day used to be one unsplittable file that AC-051 forbids deleting, so the configured ceiling
    // stopped applying exactly when a capture grew fastest. Rotation into per-day parts gives size retention whole
    // files to remove while the active file stays untouched.
    [Fact]
    public async Task Jsonl_BusyDayRotatesAndStaysInsideTheBudget()
    {
        var directory = CreateDirectory();
        var budget = 16 * 1024L;

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { MaxStorageBytes = budget });

        for (var i = 0; i < 300; i++)
        {
            await store.WriteAsync(CreatePaddedRecord(i, newestFirst: false), TestContext.Current.CancellationToken);
        }

        var sessions = Path.Combine(directory, "sessions");
        var files = Directory.GetFiles(sessions, "*.jsonl");

        Assert.True(
            files.Length > 1,
            $"a day that outgrew its budget should be split into parts, found {files.Length} file(s)");
        Assert.True(
            files.Sum(Length) <= budget + (budget / 2),
            $"the capture holds {files.Sum(Length)} bytes against a budget of {budget}");

        // Ordinal ordering over the names is how the reader walks a capture, so it has to be chronological even
        // though the day is split. Digit suffixes would sort below "jsonl" and replay a day backwards.
        var ordered = files.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var firstIndexPerFile = ordered
            .Select(path => File.ReadLines(path)
                .Where(line => line.Length > 0)
                .Select(RecordIndex)
                .DefaultIfEmpty(-1)
                .First())
            .Where(index => index >= 0)
            .ToArray();

        Assert.True(
            firstIndexPerFile.SequenceEqual(firstIndexPerFile.OrderBy(value => value)),
            $"part files ordered by name replayed a day out of order: {string.Join(",", firstIndexPerFile)}");

        var reader = new JsonlRunesvanerQueryStore(directory);
        var records = await reader.ReadRequestsAsync(null, 10_000, TestContext.Current.CancellationToken);
        Assert.NotEmpty(records);

        // Query stores return newest first, and the newest record is the one retention must never reach.
        Assert.Equal("keep-299", records[0].RequestId);
    }

    [Fact]
    public async Task Jsonl_ActiveFileSurvivesEvenAnImpossibleBudget()
    {
        var directory = CreateDirectory();

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { MaxStorageBytes = 1 });

        for (var i = 0; i < 40; i++)
        {
            await store.WriteAsync(CreatePaddedRecord(i, newestFirst: false), TestContext.Current.CancellationToken);
        }

        await store.PruneAsync(TestContext.Current.CancellationToken);

        var held = Directory
            .GetFiles(Path.Combine(directory, "sessions"), "*.jsonl")
            .SelectMany(File.ReadLines)
            .Where(line => line.Length > 0)
            .ToArray();

        Assert.NotEmpty(held);
        Assert.Contains(held, line => line.Contains("\"keep-39\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Jsonl_FileWithoutADateNameExpiresByItsWriteTime()
    {
        var directory = CreateDirectory();
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);
        var stray = Path.Combine(sessions, "notes.jsonl");
        File.WriteAllText(stray, "unparseable name");
        File.SetLastWriteTimeUtc(stray, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var store = new JsonlRunesvanerStore(
            directory,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero)),
            new RunesvanerOptions { RetentionDays = 5 });

        await store.WriteAsync(CreateRecord(0), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(stray));
    }

    [Fact]
    public async Task InMemory_HonoursRetentionWindowAndBudget()
    {
        var store = new InMemoryRunesvanerStore(new RunesvanerOptions { RetentionDays = 5 });

        await store.WriteAsync(CreateRecord(0, DateTimeOffset.UtcNow.AddDays(-10)), TestContext.Current.CancellationToken);
        await store.WriteAsync(CreateRecord(1, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        await store.PruneAsync(TestContext.Current.CancellationToken);

        var kept = Assert.Single(
            await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));
        Assert.Equal("model-1", kept.RequestModel);

        var bounded = new InMemoryRunesvanerStore(new RunesvanerOptions { MaxStorageBytes = 4096 });
        for (var i = 0; i < 100; i++)
        {
            await bounded.WriteAsync(CreatePaddedRecord(i), TestContext.Current.CancellationToken);
        }

        var records = await bounded.ReadRequestsAsync(null, 1_000, TestContext.Current.CancellationToken);
        Assert.True(records.Count < 100, "the budget has to drop something");
        Assert.Contains("keep-99", records.Select(record => record.RequestId));
    }

    private static int RecordIndex(string line)
    {
        using var document = JsonDocument.Parse(line);
        return int.Parse(
            document.RootElement.GetProperty("RequestId").GetString()!.AsSpan(5),
            CultureInfo.InvariantCulture);
    }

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

    private static async Task<int> CountAsync(SqliteRunesvanerStore store)
    {
        var records = await store.ReadRequestsAsync(null, 10_000, TestContext.Current.CancellationToken);
        return records.Count;
    }

    /// <summary>Approximates the stored size of a record, matching the units the budget is documented in.</summary>
    private static long RecordBytes(RunesvanerRequestRecord record) =>
        System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(record)) + 128;

    /// <summary>
    /// Builds a padded record. The default order treats index 0 as the newest record, which is what deleting by
    /// <c>started_at</c> should preserve; appending backends keep the last lines written instead, so those tests
    /// pass <paramref name="newestFirst" /> as false to make the file position and the timestamp agree.
    /// </summary>
    private static RunesvanerRequestRecord CreatePaddedRecord(int index, bool newestFirst = true) => new(
        "runesvaner.request.v1",
        "keep-" + index.ToString(CultureInfo.InvariantCulture),
        "Chat",
        "test",
        "model-" + index,
        "model-" + index,
        newestFirst ? DateTimeOffset.UtcNow.AddMinutes(-index) : DateTimeOffset.UtcNow.AddMinutes(index),
        1_200,
        400,
        "Ok",
        new RunesvanerUsage(100, 50, null, null, UsageSource.Provider),
        [new RunesvanerSegment(SegmentKind.Generation, 0, 1_200, false, SegmentMeasurement.Stopwatch)],
        new Dictionary<string, string> { ["pad"] = new('p', 2_000) },
        null,
        null,
        "retention-test");

    private static RunesvanerRequestRecord CreateRecord(
        int index,
        DateTimeOffset? startedAtUtc = null) => new(
        "runesvaner.request.v1",
        Guid.NewGuid().ToString("N"),
        "Chat",
        "test",
        "model-" + index,
        "model-" + index,
        startedAtUtc ?? DateTimeOffset.UtcNow,
        1_200,
        400,
        "Ok",
        new RunesvanerUsage(100, 50, null, null, UsageSource.Provider),
        [new RunesvanerSegment(SegmentKind.Generation, 0, 1_200, false, SegmentMeasurement.Stopwatch)],
        null,
        null,
        null,
        "retention-test");

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}