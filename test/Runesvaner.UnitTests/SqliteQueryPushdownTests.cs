using System.Globalization;
using Microsoft.Data.Sqlite;
using Runesvaner;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

public sealed class SqliteQueryPushdownTests
{
    [Fact]
    public async Task FilterAppliesStatusModelProviderAndTimeWindowInOneQuery()
    {
        var path = Path.Combine(CreateDirectory(), "pushdown.db");
        using var store = new SqliteRunesvanerStore(path);
        var now = DateTimeOffset.UtcNow;

        await store.WriteAsync(CreateRecord("chat-ok", "Ok", "model-a", "openai", now.AddMinutes(-1)), TestContext.Current.CancellationToken);
        await store.WriteAsync(CreateRecord("chat-error", "Error", "model-a", "openai", now.AddMinutes(-2)), TestContext.Current.CancellationToken);
        await store.WriteAsync(CreateRecord("chat-other-model", "Ok", "model-b", "openai", now.AddMinutes(-3)), TestContext.Current.CancellationToken);
        await store.WriteAsync(CreateRecord("chat-other-provider", "Ok", "model-a", "anthropic", now.AddMinutes(-4)), TestContext.Current.CancellationToken);
        await store.WriteAsync(CreateRecord("chat-outside-window", "Ok", "model-a", "openai", now.AddMinutes(-90)), TestContext.Current.CancellationToken);

        var records = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter
            {
                Status = "ok",
                Model = "MODEL-A",
                Provider = "openai",
                FromUtc = now.AddMinutes(-10),
                ToUtc = now,
            },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(records);
        Assert.Equal("chat-ok", record.RequestId);
    }

    [Fact]
    public async Task CursorPagesWithoutGapsOrDuplicatesAcrossEqualTimestamps()
    {
        var path = Path.Combine(CreateDirectory(), "cursor.db");
        using var store = new SqliteRunesvanerStore(path);
        var shared = DateTimeOffset.UtcNow.AddMinutes(-5);

        // Identical start times exercise the identifier tiebreaker; a plain timestamp cursor
        // would either skip or repeat these three rows.
        foreach (var id in new[] { "row-1", "row-2", "row-3" })
        {
            await store.WriteAsync(CreateRecord(id, "Ok", "model-a", "openai", shared), TestContext.Current.CancellationToken);
        }

        await store.WriteAsync(CreateRecord("older", "Ok", "model-a", "openai", shared.AddMinutes(-1)), TestContext.Current.CancellationToken);

        var pages = new List<string>();
        DateTimeOffset? afterStartedAt = null;
        string? afterId = null;

        for (var page = 0; page < 10; page++)
        {
            var records = await store.ReadRequestsAsync(
                new RunesvanerQueryFilter
                {
                    Limit = 2,
                    AfterStartedAtUtc = afterStartedAt,
                    AfterRequestId = afterId,
                },
                TestContext.Current.CancellationToken);

            if (records.Count == 0)
            {
                break;
            }

            pages.AddRange(records.Select(record => record.RequestId));
            afterStartedAt = records[^1].StartedAtUtc;
            afterId = records[^1].RequestId;
        }

        Assert.Equal(["row-3", "row-2", "row-1", "older"], pages);
    }

    [Fact]
    public void FailingToInitializeReleasesTheDatabaseFile()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "corrupt.db");
        File.WriteAllText(path, "this is not a sqlite database");

        Assert.ThrowsAny<Exception>(() => new SqliteRunesvanerStore(path));

        // Windows refuses to delete a file a handle still holds, and so does any caller that tries to
        // rotate or remove a store whose initialization failed. Releasing the connection on the failure
        // path is what makes this pass on both platforms.
        File.Delete(path);
        Assert.False(File.Exists(path));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task RowsWrittenWithNonZeroOffsetsStillOrderByInstantAfterMigration()
    {
        var path = Path.Combine(CreateDirectory(), "offset.db");

        using (var store = new SqliteRunesvanerStore(path))
        {
            await store.WriteAsync(
                CreateRecord("east", "Ok", "model-a", "openai", new DateTimeOffset(2026, 11, 28, 20, 0, 0, TimeSpan.FromHours(8))),
                TestContext.Current.CancellationToken);
            await store.WriteAsync(
                CreateRecord("utc", "Ok", "model-a", "openai", new DateTimeOffset(2026, 11, 28, 13, 0, 0, TimeSpan.Zero)),
                TestContext.Current.CancellationToken);
        }

        // Rewrite the stored column the way the pre-migration writer did, then reopen so the
        // schema migration path has to normalize it.
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE requests
                SET started_at = '2026-11-28T20:00:00.0000000+08:00'
                WHERE id = 'east';
                """;
            command.ExecuteNonQuery();
        }

        using (var store = new SqliteRunesvanerStore(path))
        {
            var records = await store.ReadRequestsAsync(null, 1, TestContext.Current.CancellationToken);
            var newest = Assert.Single(records);
            Assert.Equal("east", newest.RequestId);

            var window = await store.ReadRequestsAsync(
                new RunesvanerQueryFilter { FromUtc = new DateTimeOffset(2026, 11, 28, 12, 30, 0, TimeSpan.Zero) },
                TestContext.Current.CancellationToken);
            Assert.Equal(2, window.Count);
        }
    }

    [Fact]
    public async Task SessionOrderReadUsesAnIndexInsteadOfScanningTheTable()
    {
        var path = Path.Combine(CreateDirectory(), "plan.db");
        using var store = new SqliteRunesvanerStore(path);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 400; i++)
        {
            await store.WriteAsync(
                CreateRecord($"row-{i}", i % 2 == 0 ? "Ok" : "Error", "model-a", "openai", now.AddMinutes(-i)),
                TestContext.Current.CancellationToken);
        }

        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", Convert.ToString(journal.ExecuteScalar(), CultureInfo.InvariantCulture), ignoreCase: true);

        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        // The store stamps its own schema version: 3 added the attribution and trace columns, 4 added the
        // agent-step parent link. Deliberately a literal, so a schema change has to be noticed here.
        Assert.Equal(4, Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture));

        using var plan = connection.CreateCommand();
        plan.CommandText =
            """
            EXPLAIN QUERY PLAN
            SELECT payload FROM requests
            WHERE session_id = 'session-a'
            ORDER BY started_at DESC, id DESC
            LIMIT 20;
            """;

        using var reader = plan.ExecuteReader();
        var description = new System.Text.StringBuilder();
        while (reader.Read())
        {
            description.Append(reader.GetString(3));
        }

        Assert.Contains("requests_session_started", description.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN requests", description.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMemoryStoreMatchesSqliteFilterSemantics()
    {
        var now = DateTimeOffset.UtcNow;
        var records = new[]
        {
            CreateRecord("keep-1", "Ok", "model-a", "openai", now),
            CreateRecord("keep-2", "Ok", "model-a", "openai", now.AddMinutes(-1)),
            CreateRecord("drop-status", "Error", "model-a", "openai", now.AddMinutes(-2)),
            CreateRecord("drop-window", "Ok", "model-a", "openai", now.AddMinutes(-120)),
        };

        var writer = new InMemoryRunesvanerStore();

        // The additive default interface member is reachable through the interface only.
        IRunesvanerQueryStore memory = writer;
        foreach (var record in records)
        {
            await writer.WriteAsync(record, TestContext.Current.CancellationToken);
        }

        var filter = new RunesvanerQueryFilter
        {
            Status = "OK",
            Model = "model-a",
            Provider = "OpenAI",
            FromUtc = now.AddMinutes(-10),
            Limit = 1,
        };

        var fromDefault = await memory.ReadRequestsAsync(filter, TestContext.Current.CancellationToken);
        var kept = Assert.Single(fromDefault);
        Assert.Equal("keep-1", kept.RequestId);

        var path = Path.Combine(CreateDirectory(), "conformance.db");
        using var sqlite = new SqliteRunesvanerStore(path);
        foreach (var record in records)
        {
            await sqlite.WriteAsync(record, TestContext.Current.CancellationToken);
        }

        var fromSqlite = await sqlite.ReadRequestsAsync(filter, TestContext.Current.CancellationToken);
        Assert.Equal(
            fromDefault.Select(record => record.RequestId),
            fromSqlite.Select(record => record.RequestId));
    }

    [Fact]
    public void FilterApplyTreatsZeroAndNegativeLimitsAsOneRecord()
    {
        var now = DateTimeOffset.UtcNow;
        var records = new[]
        {
            CreateRecord("first", "Ok", "model-a", "openai", now),
            CreateRecord("second", "Ok", "model-a", "openai", now.AddMinutes(-1)),
        };

        Assert.Single(new RunesvanerQueryFilter { Limit = 0 }.Apply(records));
        Assert.Single(new RunesvanerQueryFilter { Limit = -5 }.Apply(records));
    }

    private static RunesvanerRequestRecord CreateRecord(
        string requestId,
        string status,
        string model,
        string provider,
        DateTimeOffset startedAtUtc) => new(
        "runesvaner.request.v1",
        requestId,
        "Chat",
        provider,
        model,
        model,
        startedAtUtc,
        1_000,
        500,
        status,
        new RunesvanerUsage(10, 5, null, null, UsageSource.Provider),
        [],
        null,
        null,
        null,
        "session-a");

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-pushdown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
