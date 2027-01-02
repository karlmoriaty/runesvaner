using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the round trip between a session list and a session query for records that arrived without a session
/// identifier. The summary is what an operator clicks, so the key it shows has to select the same rows again:
/// the previous behaviour grouped those records under a per-record date, displayed it as though it were a
/// session, and then queried to an empty table (issue #16).
/// </summary>
public sealed class SessionlessQueryTests
{
    [Fact]
    public void Aggregator_GroupsSessionlessRecordsUnderAQueryableKey()
    {
        var records = new[]
        {
            Record("a", null),
            Record("b", string.Empty),
            Record("c", "01JQREALSESSION"),
        };

        var sessions = RunesvanerSessionAggregator.Aggregate(records);

        var sessionless = Assert.Single(
            sessions,
            session => session.SessionId == RunesvanerQueryFilter.NoSessionKey);

        Assert.Equal(2, sessionless.Requests);
        Assert.Equal(1, Assert.Single(sessions, s => s.SessionId == "01JQREALSESSION").Requests);

        // A date-shaped stand-in would have been indistinguishable from a real session in the list, which is how
        // this went unnoticed for as long as it did.
        Assert.DoesNotContain(sessions, session => session.SessionId.StartsWith("20", StringComparison.Ordinal));
    }

    [Fact]
    public void FilterRoundTripsTheKeyTheAggregatorProduced()
    {
        var records = new[]
        {
            Record("a", null),
            Record("b", string.Empty),
            Record("c", "01JQREALSESSION"),
        };

        var sessionless = new RunesvanerQueryFilter
        {
            SessionId = RunesvanerQueryFilter.NoSessionKey,
        }.Apply(records);

        Assert.Equal(
            ["a", "b"],
            sessionless.Select(record => record.RequestId).Order(StringComparer.Ordinal).ToArray());

        var real = new RunesvanerQueryFilter { SessionId = "01JQREALSESSION" }.Apply(records);

        Assert.Equal("c", Assert.Single(real).RequestId);
    }

    [Fact]
    public async Task SQLiteSelectsTheSessionlessRowsItStoredAsNull()
    {
        var path = Path.Combine(CreateDirectory(), "sessionless.db");
        using var store = new SqliteRunesvanerStore(path);

        await store.WriteAsync(Record("a", null), TestContext.Current.CancellationToken);
        await store.WriteAsync(Record("b", "01JQREALSESSION"), TestContext.Current.CancellationToken);

        var viaFilter = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { SessionId = RunesvanerQueryFilter.NoSessionKey },
            TestContext.Current.CancellationToken);

        Assert.Equal("a", Assert.Single(viaFilter).RequestId);

        // The overload the older callers use has to agree with the filter path.
        var viaSessionArgument = await store.ReadRequestsAsync(
            RunesvanerQueryFilter.NoSessionKey,
            10,
            TestContext.Current.CancellationToken);

        Assert.Equal("a", Assert.Single(viaSessionArgument).RequestId);

        var real = await store.ReadRequestsAsync(
            "01JQREALSESSION",
            10,
            TestContext.Current.CancellationToken);

        Assert.Equal("b", Assert.Single(real).RequestId);
    }

    [Fact]
    public async Task EveryReadPathAgreesOnWhichRowsAreSessionless()
    {
        var records = new[]
        {
            Record("null-session", null),
            Record("empty-session", string.Empty),
            Record("real-session", "01JQREALSESSION"),
        };

        var expected = new[] { "empty-session", "null-session" };

        var memory = new InMemoryRunesvanerStore();

        // The added member is reachable through the interface only, which is how the callers see it too.
        IRunesvanerQueryStore memoryStore = memory;

        foreach (var record in records)
        {
            await memory.WriteAsync(record, TestContext.Current.CancellationToken);
        }

        await AssertSessionlessAsync("in-memory", memoryStore, expected);

        using (var sqlite = new SqliteRunesvanerStore(Path.Combine(CreateDirectory(), "parity.db")))
        {
            foreach (var record in records)
            {
                await sqlite.WriteAsync(record, TestContext.Current.CancellationToken);
            }

            await AssertSessionlessAsync("sqlite", sqlite, expected);
        }

        var directory = CreateDirectory();
        var jsonl = new JsonlRunesvanerStore(directory);
        foreach (var record in records)
        {
            await jsonl.WriteAsync(record, TestContext.Current.CancellationToken);
        }

        await AssertSessionlessAsync("jsonl", new JsonlRunesvanerQueryStore(directory), expected);
    }

    [Fact]
    public void SessionlessAggregateCanBeFedStraightBackIntoTheQuery()
    {
        var records = new[] { Record("a", null), Record("b", null), Record("c", "01JQREALSESSION") };

        var listed = RunesvanerSessionAggregator.Aggregate(records);
        var clicked = listed.OrderByDescending(session => session.StartedAtUtc).First();

        var selected = new RunesvanerQueryFilter { SessionId = clicked.SessionId }.Apply(records);

        Assert.Equal(clicked.Requests, selected.Count);
    }

    private static async Task AssertSessionlessAsync(
        string label,
        IRunesvanerQueryStore store,
        string[] expected)
    {
        var viaFilter = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { SessionId = RunesvanerQueryFilter.NoSessionKey },
            TestContext.Current.CancellationToken);

        Assert.Equal(
            expected,
            viaFilter.Select(record => record.RequestId).Order(StringComparer.Ordinal).ToArray());

        var viaArgument = await store.ReadRequestsAsync(
            RunesvanerQueryFilter.NoSessionKey,
            10,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            expected,
            viaArgument.Select(record => record.RequestId).Order(StringComparer.Ordinal).ToArray());
    }

    private static RunesvanerRequestRecord Record(string id, string? sessionId) => new(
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
        sessionId);

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-sessionless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
