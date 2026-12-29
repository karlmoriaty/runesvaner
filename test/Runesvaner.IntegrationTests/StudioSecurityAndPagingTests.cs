using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.IntegrationTests;

/// <summary>Covers the Studio API rows of docs/12-testing-and-benchmarks.md §4.4.</summary>
public sealed class StudioSecurityAndPagingTests
{
    [Fact]
    public async Task EmptyTokenOverrideDoesNotDisableAuthentication()
    {
        var dataPath = CreateDirectory();

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record("blank-token", "session-blank"), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath, token: string.Empty);
            using var client = factory.CreateClient();

            // An anonymous empty-bearer request must not match a regenerated secret.
            var bypass = await client.GetAsync("/api/requests", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, bypass.StatusCode);

            var wrong = await client.GetAsync("/api/sessions", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task ApiRepliesCarryTheBrowserHardeningHeaders()
    {
        var dataPath = CreateDirectory();

        try
        {
            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var response = await client.GetAsync("/api/requests", TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
            Assert.Equal("DENY", Single(response, "X-Frame-Options"));
            Assert.Equal("no-referrer", Single(response, "Referrer-Policy"));
            Assert.Contains("default-src 'self'", Single(response, "Content-Security-Policy"), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task CrossOriginReadIsRejected()
    {
        var dataPath = CreateDirectory();

        try
        {
            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/requests");
            request.Headers.TryAddWithoutValidation("Origin", "http://evil.example");

            var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task HealthReportsVersionWithoutTheDataPath()
    {
        var dataPath = CreateDirectory();

        try
        {
            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var body = await client.GetStringAsync("/api/health", TestContext.Current.CancellationToken);

            Assert.DoesNotContain(dataPath, body, StringComparison.Ordinal);
            Assert.Contains("\"sqliteFallback\":false", body, StringComparison.Ordinal);
            Assert.DoesNotContain("0.1.0", body, StringComparison.Ordinal);
            Assert.Contains("0.3.0", body, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task CursorPagesTheRequestsEndpointInSql()
    {
        var dataPath = CreateDirectory();
        var first = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record("row-1", "session-page", startedAt: first), TestContext.Current.CancellationToken);
            await store.WriteAsync(Record("row-2", "session-page", startedAt: first.AddMinutes(1)), TestContext.Current.CancellationToken);
            await store.WriteAsync(Record("row-3", "session-page", startedAt: first.AddMinutes(2)), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var page = await IdsAsync(client, "/api/requests?limit=2", TestContext.Current.CancellationToken);
            Assert.Equal(["row-3", "row-2"], page);

            var second = await IdsAsync(
                client,
                $"/api/requests?limit=2&afterStartedAt={Uri.EscapeDataString(first.AddMinutes(1).ToString("O"))}&afterId=row-2",
                TestContext.Current.CancellationToken);
            Assert.Equal(["row-1"], second);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task OversizedAndBoundedParametersAreIgnoredInsteadOfQueried()
    {
        var dataPath = CreateDirectory();

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record("row-keep", "session-keep"), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var ids = await IdsAsync(
                client,
                "/api/requests?session=" + new string('x', 400),
                TestContext.Current.CancellationToken);
            Assert.Equal(["row-keep"], ids);

            var clamped = await IdsAsync(
                client,
                "/api/requests?limit=999999",
                TestContext.Current.CancellationToken);
            Assert.Single(clamped);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task StudioReadsTheSqliteBackendWhenTheDatabaseExists()
    {
        var dataPath = CreateDirectory();
        var database = Path.Combine(dataPath, "runesvaner.db");

        try
        {
            using (var store = new SqliteRunesvanerStore(database))
            {
                await store.WriteAsync(Record("sql-1", "session-sql"), TestContext.Current.CancellationToken);
                await store.WriteAsync(Record("sql-2", "session-sql", status: "Error"), TestContext.Current.CancellationToken);
            }

            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var health = await client.GetStringAsync("/api/health", TestContext.Current.CancellationToken);
            Assert.Contains("SqliteRunesvanerStore", health, StringComparison.Ordinal);
            Assert.Contains("false", health, StringComparison.Ordinal);

            var errors = await IdsAsync(client, "/api/requests?status=error", TestContext.Current.CancellationToken);
            Assert.Equal(["sql-2"], errors);

            var detail = await client.GetAsync("/api/requests/sql-1", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task MissingDatabaseFallsBackToJsonlAndSaysSo()
    {
        var dataPath = CreateDirectory();
        var database = Path.Combine(dataPath, "runesvaner.db");
        File.WriteAllText(database, "this is not a sqlite database");

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record("jsonl-1", "session-jsonl"), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var health = await client.GetStringAsync("/api/health", TestContext.Current.CancellationToken);
            Assert.Contains("\"sqliteFallback\":true", health, StringComparison.Ordinal);

            var ids = await IdsAsync(client, "/api/requests", TestContext.Current.CancellationToken);
            Assert.Equal(["jsonl-1"], ids);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task RetriedCallsAreProjectedWithTheirAttemptCount()
    {
        var dataPath = CreateDirectory();

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);

            // A 5xx retry: the provider may have billed both attempts, which the list has to surface.
            await store.WriteAsync(
                Record("retry-1", "session-retry", startedAt: null) with
                {
                    Attempt = 2,
                    PossibleDuplicateBilling = true,
                },
                TestContext.Current.CancellationToken);
            await store.WriteAsync(Record("single-1", "session-retry"), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath, token: "test-token");
            using var client = Authorized(factory);

            var body = await client.GetStringAsync("/api/requests", TestContext.Current.CancellationToken);

            Assert.Contains("\"attempt\":2", body, StringComparison.Ordinal);
            Assert.Contains("\"possibleDuplicateBilling\":true", body, StringComparison.Ordinal);
            Assert.Contains("\"attempt\":1", body, StringComparison.Ordinal);

            var detail = await client.GetStringAsync("/api/requests/retry-1", TestContext.Current.CancellationToken);
            Assert.Contains("attempt", detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private static string? Single(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static async Task<string[]> IdsAsync(
        HttpClient client,
        string path,
        CancellationToken cancellationToken)
    {
        var body = await client.GetStringAsync(path, cancellationToken);
        using var document = JsonDocument.Parse(body);

        return document.RootElement.EnumerateArray()
            .Select(row => row.GetProperty("requestId").GetString())
            .ToArray()!;
    }

    private static HttpClient Authorized(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        return client;
    }

    private static string CreateDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-studio-security-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class StudioFactory : WebApplicationFactory<Program>
    {
        private readonly string _dataPath;
        private readonly string _token;

        public StudioFactory(string dataPath, string token)
        {
            _dataPath = dataPath;
            _token = token;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Studio:Token", _token);
            builder.UseSetting("Studio:DataPath", _dataPath);
        }
    }

    private static RunesvanerRequestRecord Record(
        string requestId,
        string sessionId,
        string status = "Ok",
        DateTimeOffset? startedAt = null) => new(
        "runesvaner.request.v1",
        requestId,
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        startedAt ?? DateTimeOffset.UtcNow,
        1_000,
        500,
        status,
        new RunesvanerUsage(10, 5, null, null, UsageSource.Provider),
        [new RunesvanerSegment(SegmentKind.Generation, 0, 1_000, false, SegmentMeasurement.Stopwatch)],
        null,
        null,
        null,
        sessionId);
}
