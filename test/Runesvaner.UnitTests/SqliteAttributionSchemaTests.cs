using System.Text.Json;
using Microsoft.Data.Sqlite;
using Runesvaner;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the attribution and trace columns docs/05-technical-design.md §9.2 asks for, including the upgrade
/// path: a database captured before those existed must come back with the columns filled from the payload and
/// indexed, because §9.2 lists feature, tenant_hash, status and started_at as indexed.
/// </summary>
public sealed class SqliteAttributionSchemaTests
{
    [Fact]
    public async Task AttributionColumnsAreWrittenAndFiltered()
    {
        var path = Path.Combine(CreateDirectory(), "attribution.db");
        using var store = new SqliteRunesvanerStore(path);

        await store.WriteAsync(Record(
            "r-1",
            application: "checkout",
            environment: "prod",
            tenantHash: "abcdef0123456789",
            traceId: "0123456789abcdef0123456789abcdef",
            feature: "summary",
            cost: 0.5m), TestContext.Current.CancellationToken);

        await store.WriteAsync(Record(
            "r-2",
            application: "other",
            environment: "prod",
            tenantHash: "9876543210fedcba",
            traceId: "ffee00000000000000000000000000ff",
            feature: "chat",
            cost: 0.05m), TestContext.Current.CancellationToken);

        var byApplication = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Application = "checkout" },
            TestContext.Current.CancellationToken);
        Assert.Equal("r-1", Assert.Single(byApplication).RequestId);

        var byEnvironmentAndTenant = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Environment = "prod", TenantHash = "9876543210fedcba" },
            TestContext.Current.CancellationToken);
        Assert.Equal("r-2", Assert.Single(byEnvironmentAndTenant).RequestId);

        var byFeature = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { Feature = "summary" },
            TestContext.Current.CancellationToken);
        Assert.Equal("r-1", Assert.Single(byFeature).RequestId);

        var byTrace = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { TraceId = "0123456789ABCDEF0123456789ABCDEF" },
            TestContext.Current.CancellationToken);
        Assert.Equal("r-1", Assert.Single(byTrace).RequestId);

        var byCost = await store.ReadRequestsAsync(
            new RunesvanerQueryFilter { MinCost = 0.1m },
            TestContext.Current.CancellationToken);
        Assert.Equal("r-1", Assert.Single(byCost).RequestId);
    }

    [Fact]
    public async Task AttributionQueriesUseTheIndexes()
    {
        var path = Path.Combine(CreateDirectory(), "indexes.db");
        using (var store = new SqliteRunesvanerStore(path))
        {
            for (var i = 0; i < 300; i++)
            {
                await store.WriteAsync(
                    Record($"row-{i}", "checkout", "prod", "abcdef0123456789", null, "summary", 0.01m),
                    TestContext.Current.CancellationToken);
            }
        }

        foreach (var (sql, index) in new[]
        {
            ($"SELECT payload FROM requests WHERE app = 'checkout' ORDER BY started_at DESC LIMIT 20", "requests_app_started"),
            ($"SELECT payload FROM requests WHERE tenant_hash = 'abcdef0123456789' ORDER BY started_at DESC LIMIT 20", "requests_tenant_started"),
            ($"SELECT payload FROM requests WHERE feature = 'summary' ORDER BY started_at DESC LIMIT 20", "requests_feature_started"),
            ("SELECT payload FROM requests WHERE trace_id = 'x'", "requests_trace"),
        })
        {
            Assert.True(
                QueryPlan(path, sql).Contains(index, StringComparison.Ordinal),
                $"expected {index} in plan: {QueryPlan(path, sql)}");
        }
    }

    [Fact]
    public async Task OldRowsGainFeatureAndCostFromThePayload()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "legacy.db");

        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var create = connection.CreateCommand();

            // The shape written before the attribution columns existed.
            create.CommandText =
                """
                CREATE TABLE requests (
                    id TEXT PRIMARY KEY,
                    started_at TEXT NOT NULL,
                    session_id TEXT NULL,
                    operation TEXT NOT NULL,
                    provider TEXT NULL,
                    model TEXT NULL,
                    status TEXT NOT NULL,
                    duration_us INTEGER NOT NULL,
                    ttft_us INTEGER NULL,
                    payload TEXT NOT NULL
                );
                """;
            create.ExecuteNonQuery();

            using var insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO requests VALUES ('old-1', $started, NULL, 'Chat', 'openai', 'gpt-5', 'Ok', 1000, NULL, $payload);";
            insert.Parameters.AddWithValue("$started", "2026-11-28T00:00:00.0000000+00:00");
            insert.Parameters.AddWithValue("$payload", Payload());
            insert.ExecuteNonQuery();
        }

        using (var store = new SqliteRunesvanerStore(path))
        {
            var byFeature = await store.ReadRequestsAsync(
                new RunesvanerQueryFilter { Feature = "migration.feature" },
                TestContext.Current.CancellationToken);
            Assert.Equal("old-1", Assert.Single(byFeature).RequestId);

            var byCost = await store.ReadRequestsAsync(
                new RunesvanerQueryFilter { MinCost = 0.4m },
                TestContext.Current.CancellationToken);
            Assert.Equal("old-1", Assert.Single(byCost).RequestId);
        }
    }

    private static string QueryPlan(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"EXPLAIN QUERY PLAN {sql};";

        var plan = new System.Text.StringBuilder();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            plan.Append(reader.GetString(3)).Append(' ');
        }

        return plan.ToString();
    }

    private static string Payload()
        => JsonSerializer.Serialize(
            new RunesvanerRequestRecord(
                "runesvaner.request.v1",
                "old-1",
                "Chat",
                "openai",
                "gpt-5",
                "gpt-5",
                new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero),
                1_000,
                null,
                "Ok",
                new RunesvanerUsage(100, 50, null, null, UsageSource.Provider),
                [],
                new Dictionary<string, string> { ["feature"] = "migration.feature" },
                new CostBreakdown("USD", 0.5m, 0m, 0m, null, 0.5m, CostStatus.Known, "v1", "openai/gpt-5")),
            RunesvanerJsonContext.Default.RunesvanerRequestRecord);

    private static RunesvanerRequestRecord Record(
        string id,
        string? application,
        string? environment,
        string? tenantHash,
        string? traceId,
        string? feature,
        decimal cost) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
        1_000,
        null,
        "Ok",
        new RunesvanerUsage(100, 50, null, null, UsageSource.Provider),
        [],
        feature is null ? null : new Dictionary<string, string> { ["feature"] = feature },
        new CostBreakdown("USD", cost, 0m, 0m, null, cost, CostStatus.Known, "v1", "openai/gpt-5"),
        null,
        "session-attribution",
        null,
        1,
        false,
        1,
        application,
        environment,
        tenantHash,
        null,
        new RunesvanerTraceContext(traceId, null, null));

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
