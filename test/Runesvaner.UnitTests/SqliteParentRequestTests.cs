using Microsoft.Data.Sqlite;
using Runesvaner;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the agent-step link in storage: the parent identifier is written to its own column so a step's
/// children can be fetched without reading every payload (docs/06-observability-model.md §11,
/// docs/05-technical-design.md §9.2), and a database captured before the column existed has it filled from the
/// payload on upgrade.
/// </summary>
public sealed class SqliteParentRequestTests
{
    [Fact]
    public async Task ParentRequestIdIsColumnAndFilter()
    {
        var path = Path.Combine(CreateDirectory(), "parent.db");
        using var store = new SqliteRunesvanerStore(path);

        await store.WriteAsync(Record("step-1", parent: null), TestContext.Current.CancellationToken);
        await store.WriteAsync(Record("child-1", parent: "step-1"), TestContext.Current.CancellationToken);
        await store.WriteAsync(Record("child-2", parent: "step-1"), TestContext.Current.CancellationToken);
        await store.WriteAsync(Record("other-1", parent: "step-2"), TestContext.Current.CancellationToken);
        await store.FlushAsync(TestContext.Current.CancellationToken);

        var children = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { ParentRequestId = "step-1" },
            TestContext.Current.CancellationToken);

        Assert.Equal(["child-1", "child-2"], children.Select(record => record.RequestId).Order(StringComparer.Ordinal));
        Assert.All(children, record => Assert.Equal("step-1", record.ParentRequestId));

        // The column, not the payload, is what makes the subset cheap to find.
        Assert.True(HasIndex(path, "requests_parent"));
        Assert.Equal("step-1", Column(path, "child-1"));

        var step = (await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { ParentRequestId = null, Limit = 10 },
            TestContext.Current.CancellationToken))
            .Single(record => record.RequestId == "step-1");

        Assert.Null(step.ParentRequestId);
    }

    [Fact]
    public async Task LegacyRowsGetTheirParentFromThePayload()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "legacy-parent.db");

        using (var setup = new SqliteRunesvanerStore(path))
        {
            await setup.WriteAsync(Record("child-1", parent: "step-1"), TestContext.Current.CancellationToken);
            await setup.FlushAsync(TestContext.Current.CancellationToken);
        }

        // Simulate a capture written before the column existed, including a payload that carries the link.
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();

            // Stand in for a capture written by the previous release: no parent column, and a schema version
            // that predates it, so reopening has to upgrade it.
            using var downgrade = connection.CreateCommand();
            downgrade.CommandText = "PRAGMA user_version = 3;";
            downgrade.ExecuteNonQuery();

            using var clear = connection.CreateCommand();
            clear.CommandText = "UPDATE requests SET parent_request_id = NULL WHERE id = 'child-1';";
            clear.ExecuteNonQuery();
        }

        using (var reopened = new SqliteRunesvanerStore(path))
        {
            var children = await reopened.ReadRequestsAsync(
                new RunesvanerQueryFilter { ParentRequestId = "step-1" },
                TestContext.Current.CancellationToken);

            Assert.Equal("child-1", Assert.Single(children).RequestId);
            Assert.Equal("step-1", Column(path, "child-1"));
        }
    }

    [Fact]
    public async Task UnlinkedRecordsAreNotReturnedForAStep()
    {
        var path = Path.Combine(CreateDirectory(), "unlinked.db");
        using var store = new SqliteRunesvanerStore(path);

        await store.WriteAsync(Record("step-1", parent: null), TestContext.Current.CancellationToken);
        await store.WriteAsync(Record("child-1", parent: "step-1"), TestContext.Current.CancellationToken);
        await store.FlushAsync(TestContext.Current.CancellationToken);

        var stepless = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { ParentRequestId = "missing-step" },
            TestContext.Current.CancellationToken);

        Assert.Empty(stepless);
    }

    private static RunesvanerRequestRecord Record(string id, string? parent) => new(
        "runesvaner.request.v1",
        id,
        parent is null ? "Agent" : "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        DateTimeOffset.UtcNow,
        1_000,
        null,
        "Ok",
        new RunesvanerUsage(10, 5, null, null, UsageSource.Provider),
        [],
        null,
        null,
        null,
        "session-parent",
        null,
        1,
        false,
        1,
        null,
        null,
        null,
        null,
        default,
        parent);

    private static string? Column(string path, string id)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT parent_request_id FROM requests WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);

        return command.ExecuteScalar() as string;
    }

    private static bool HasIndex(string path, string name)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
        command.Parameters.AddWithValue("$name", name);

        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-parent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
