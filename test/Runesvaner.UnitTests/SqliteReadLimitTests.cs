using System.Text;
using Microsoft.Data.Sqlite;
using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the stored-payload bound on the database read path, which has to behave like the JSONL one:
/// docs/09-security-privacy.md §5 lists line size, nesting depth and field count as limits on a capture, and a
/// capture handed over as an attachment can be a <c>.db</c> file just as easily as a directory of lines.
/// </summary>
public sealed class SqliteReadLimitTests
{
    [Fact]
    public async Task OverLongPayload_IsSkippedAndTheRestStaysQueryable()
    {
        var path = Path.Combine(CreateDirectory(), "long-payload.db");

        using (var setup = new SqliteRunesvanerStore(path))
        {
            await setup.WriteAsync(Record("good-1"), TestContext.Current.CancellationToken);
            await setup.WriteAsync(Record("good-2"), TestContext.Current.CancellationToken);
            await setup.FlushAsync(TestContext.Current.CancellationToken);
        }

        Insert(path, "huge", "{\"pad\":\"" + new string('x', RunesvanerJsonLimits.MaxLineLength + 16) + "\"}");

        var audit = new RunesvanerReadAudit();
        IReadOnlyList<RunesvanerRequestRecord> records;

        using (var store = new SqliteRunesvanerStore(path, readObserver: audit))
        {
            records = await store.ReadRequestsAsync(
                null,
                RunesvanerQueryFilter.Unbounded,
                TestContext.Current.CancellationToken);
        }

        Assert.Equal(
            ["good-1", "good-2"],
            records.Select(record => record.RequestId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(1, audit.OverLineLength);
        Assert.Equal("1 skipped: 1 over the line-length bound", audit.ToString());

        // Named well enough to say which table and which row, because the reader's output is what an analyst
        // reconciles a cost figure against.
        Assert.Contains("requests", audit.Examples()[0], StringComparison.Ordinal);
        Assert.Contains("row ", audit.Examples()[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeeplyNestedPayload_IsSkippedByName()
    {
        var path = Path.Combine(CreateDirectory(), "deep-payload.db");

        using (var setup = new SqliteRunesvanerStore(path))
        {
            await setup.WriteAsync(Record("good-1"), TestContext.Current.CancellationToken);
            await setup.FlushAsync(TestContext.Current.CancellationToken);
        }

        var depth = RunesvanerJsonLimits.MaxDepth * 2;
        var nested = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            nested.Append("{\"x\":");
        }

        nested.Append('1');
        for (var i = 0; i < depth; i++)
        {
            nested.Append('}');
        }

        Insert(path, "deep", nested.ToString());

        var audit = new RunesvanerReadAudit();
        using var store = new SqliteRunesvanerStore(path, readObserver: audit);

        var records = await store.ReadRequestsAsync(
            sessionId: null,
            limit: RunesvanerQueryFilter.Unbounded,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("good-1", Assert.Single(records).RequestId);
        Assert.Equal(1, audit.OverDepth);
        Assert.Equal("1 skipped: 1 nested too deeply", audit.ToString());
    }

    [Fact]
    public async Task FilteredReadReportsThePayloadsItRefused()
    {
        var path = Path.Combine(CreateDirectory(), "filtered.db");

        using (var setup = new SqliteRunesvanerStore(path))
        {
            await setup.WriteAsync(Record("good-1"), TestContext.Current.CancellationToken);
            await setup.FlushAsync(TestContext.Current.CancellationToken);
        }

        Insert(path, "bad", "{\"Tags\":{\"key\":}}");

        var audit = new RunesvanerReadAudit();
        using var store = new SqliteRunesvanerStore(path, readObserver: audit);

        // The same rows arrive through the pushed-down filter path, which has to refuse them for the same
        // reason the plain read does, or a filtered view disagrees with an unfiltered one.
        var records = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Model = "echo-1" },
            TestContext.Current.CancellationToken);

        Assert.Equal("good-1", Assert.Single(records).RequestId);
        Assert.Equal(1, audit.Malformed);
    }

    [Fact]
    public async Task CaptureSourceReportsSkippedRecordsWhicheverBackendIsUsed()
    {
        var directory = CreateDirectory();
        var audit = new RunesvanerReadAudit();

        var writer = new JsonlRunesvanerStore(directory);
        await writer.WriteAsync(Record("ok"), TestContext.Current.CancellationToken);

        File.AppendAllText(
            SessionFile(directory),
            "{\"Tags\":{\"pad\":\"xxxx}}" + Environment.NewLine);

        var throughReadAll = RunesvanerCaptureSources.ReadAll(directory, audit);
        Assert.Equal("ok", Assert.Single(throughReadAll).RequestId);
        Assert.Equal(1, audit.Rejected);

        // The factory path, which is what Studio and the CLI construct.
        var opened = RunesvanerCaptureSources.Open(directory, audit);
        var throughStore = await opened.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken);

        Assert.Equal("ok", Assert.Single(throughStore).RequestId);
        Assert.Equal(2, audit.Rejected);

        if (opened is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    [Fact]
    public async Task OverLongPayload_IsRefusedWithoutItsCostGrowingWithTheValue()
    {
        // Same reasoning as the JSONL case and for the same reason: what the projection guarantees is that the
        // cost of refusing is set by the bound rather than by the stored value, and that is a statement about
        // two refusals rather than about an absolute number a particular runner happens to produce.
        var small = await CostOfRefusingAsync(2);
        var large = await CostOfRefusingAsync(16);

        Assert.Equal(1, large.KeptRecords);
        Assert.True(
            large.Allocated <= (small.Allocated * 2) + (256 * 1024),
            $"refusing 2x cost {small.Allocated / 1024} KB and 16x cost {large.Allocated / 1024} KB");
        Assert.True(large.Allocated < large.StoredChars, "the whole payload crossed into the process");
    }

    [Fact]
    public async Task APayloadAtTheBoundIsStillRead()
    {
        var path = Path.Combine(CreateDirectory(), "edge-payload.db");

        // The projection cuts at the bound plus one, so a row that is exactly at the limit must survive: an off
        // by one here would silently drop legitimate records, which is worse than the case being defended.
        var filler = new string('m', 2_000);
        var record = Record("edge") with { Tags = new Dictionary<string, string> { ["filler"] = filler } };

        var audit = new RunesvanerReadAudit();
        using var store = new SqliteRunesvanerStore(path, readObserver: audit);

        await store.WriteAsync(record, TestContext.Current.CancellationToken);
        await store.FlushAsync(TestContext.Current.CancellationToken);

        var read = await store.ReadRequestsAsync(sessionId: null, 10, TestContext.Current.CancellationToken);

        Assert.Equal("edge", Assert.Single(read).RequestId);
        Assert.Equal(filler, Assert.Single(read).Tags?["filler"]);
        Assert.Equal(0, audit.Rejected);
    }

    private static async Task<(long Allocated, int KeptRecords, int StoredChars)> CostOfRefusingAsync(
        int multipleOfBound)
    {
        var path = Path.Combine(CreateDirectory(), $"cost-{multipleOfBound}.db");
        var stored = multipleOfBound * RunesvanerJsonLimits.MaxLineLength;

        using (var setup = new SqliteRunesvanerStore(path))
        {
            await setup.WriteAsync(Record("good-1"), CancellationToken.None);
            await setup.FlushAsync(CancellationToken.None);
        }

        Insert(path, "huge", "{\"pad\":\"" + new string('w', stored) + "\"}");

        using var store = new SqliteRunesvanerStore(path, readObserver: new RunesvanerReadAudit());
        _ = await store.ReadRequestsAsync(sessionId: null, 10, CancellationToken.None);

        var before = GC.GetTotalAllocatedBytes(true);
        var records = await store.ReadRequestsAsync(sessionId: null, 10, CancellationToken.None);

        return (GC.GetTotalAllocatedBytes(true) - before, records.Count, stored);
    }

    private static void Insert(string path, string id, string payload)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        using var insert = connection.CreateCommand();
        // Columns the pushed-down predicates use are filled in, so a row that is supposed to reach the parser
        // does reach it. Otherwise the test would only be measuring an SQL filter that never saw the payload.
        insert.CommandText = """
            INSERT INTO requests (
                id, started_at, session_id, operation, provider, model, status, duration_us, payload)
            VALUES (
                $id,
                '2026-11-28T12:30:00.0000000+00:00',
                'session-limits',
                'Chat',
                'openai',
                'echo-1',
                'Ok',
                1000,
                $payload);
            """;
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$payload", payload);
        insert.ExecuteNonQuery();
    }

    private static string SessionFile(string directory)
        => Path.Combine(
            directory,
            "sessions",
            $"{DateOnly.FromDateTime(DateTime.UtcNow):yyyyMMdd}.jsonl");

    private static RunesvanerRequestRecord Record(string id) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        "openai",
        "echo-1",
        null,
        new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
        1_000,
        null,
        "Ok",
        null,
        [],
        null,
        null,
        null,
        "session-limits");

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-sqlite-limits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
