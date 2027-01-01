using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.IntegrationTests;

public sealed class StudioApiTests
{
    [Fact]
    public async Task Costs_RequiresTokenAndReturnsSummary()
    {
        var dataPath = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-studio-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record(), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath);
            using var anonymous = factory.CreateClient();

            var unauthorized = await anonymous.GetAsync(
                "/api/costs",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", "test-token");

            var response = await client.GetAsync(
                "/api/costs",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var costs = await response.Content.ReadFromJsonAsync<List<CostRow>>(
                TestContext.Current.CancellationToken);
            Assert.NotNull(costs);

            var row = Assert.Single(costs!);
            Assert.Equal("sample-rag", row.Provider);
            Assert.Equal("echo-1", row.Model);
            Assert.Equal(1, row.Priced);
            Assert.Equal(0.000009m, row.Total);

            var detailResponse = await client.GetAsync(
                "/api/requests/studio-1",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);

            var detailJson = await detailResponse.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken);
            Assert.Contains("\"requestId\":\"studio-1\"", detailJson);
            Assert.Contains("\"segments\":", detailJson);
            Assert.Contains("\"Embedding\"", detailJson);

            var missing = await client.GetAsync(
                "/api/requests/not-found",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            var sessionsResponse = await client.GetAsync(
                "/api/sessions",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, sessionsResponse.StatusCode);
            var sessionsJson = await sessionsResponse.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken);
            Assert.Contains("studio-session", sessionsJson);
            Assert.Contains("\"totalCost\":0.000009", sessionsJson);

            var filtered = await client.GetAsync(
                "/api/requests?session=studio-session",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
            var filteredJson = await filtered.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken);
            Assert.Contains("\"sessionId\":\"studio-session\"", filteredJson);

            using var badHostRequest = new HttpRequestMessage(HttpMethod.Get, "/");
            badHostRequest.Headers.Host = "evil.example";
            var badHost = await anonymous.SendAsync(
                badHostRequest,
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, badHost.StatusCode);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private sealed class StudioFactory : WebApplicationFactory<Program>
    {
        private readonly string _dataPath;

        public StudioFactory(string dataPath) => _dataPath = dataPath;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Studio:Token", "test-token");
            builder.UseSetting("Studio:DataPath", _dataPath);
        }
    }

    [Fact]
    public async Task Health_ReportsRecordsTheReaderRefused()
    {
        var dataPath = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-studio-limits",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record(), TestContext.Current.CancellationToken);

            // A record longer than the parse bound, which is what an attachment crafted to hurt a reader looks
            // like. Studio must still open the capture, and must still say it dropped something.
            var sessionFile = Directory.GetFiles(Path.Combine(dataPath, "sessions"), "*.jsonl").Single();
            File.AppendAllText(
                sessionFile,
                "{\"Tags\":{\"pad\":\"" + new string('z', RunesvanerJsonLimits.MaxLineLength + 8) + "\"}}"
                    + Environment.NewLine);

            using var factory = new StudioFactory(dataPath);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", "test-token");

            var listing = await client.GetFromJsonAsync<List<RequestRow>>(
                "/api/requests?limit=10",
                TestContext.Current.CancellationToken);

            Assert.NotNull(listing);
            Assert.Equal("studio-1", Assert.Single(listing!).RequestId);

            var health = await client.GetFromJsonAsync<HealthResponse>(
                "/api/health",
                TestContext.Current.CancellationToken);

            Assert.NotNull(health);
            Assert.Equal(1, health!.SkippedRecords);
            Assert.Contains("line-length", health.SkippedDetail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task Children_ReturnsTheStepsOfOneAgentTurnInOrder()
    {
        var dataPath = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-studio-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record(parent: null), TestContext.Current.CancellationToken);
            await store.WriteAsync(Record(parent: "studio-1", id: "child-late"), TestContext.Current.CancellationToken);
            await store.WriteAsync(Record(parent: "studio-1", id: "child-early"), TestContext.Current.CancellationToken);
            await store.WriteAsync(Record(parent: "studio-2", id: "elsewhere"), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", "test-token");

            var children = await client.GetFromJsonAsync<List<ChildRow>>(
                "/api/requests/studio-1/children",
                TestContext.Current.CancellationToken);

            Assert.NotNull(children);
            Assert.Equal(["child-early", "child-late"], children!.Select(child => child.RequestId));

            // The same subset through the list endpoint, because the UI filters there.
            var filtered = await client.GetFromJsonAsync<List<RequestRow>>(
                "/api/requests?parent=studio-1",
                TestContext.Current.CancellationToken);

            Assert.NotNull(filtered);
            Assert.Equal(["child-early", "child-late"], filtered!.Select(row => row.RequestId).Order(StringComparer.Ordinal));
            Assert.All(filtered, row => Assert.Equal("studio-1", row.ParentRequestId));

            var missing = await client.GetAsync(
                "/api/requests/no-such-step/children",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
            Assert.Empty((await missing.Content.ReadFromJsonAsync<List<ChildRow>>(
                TestContext.Current.CancellationToken))!);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task ASessionlessRowInTheListSelectsItsRequests()
    {
        var dataPath = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-studio-sessionless",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(
                Record(id: "anon-1", sessionId: null),
                TestContext.Current.CancellationToken);
            await store.WriteAsync(
                Record(id: "anon-2", sessionId: string.Empty),
                TestContext.Current.CancellationToken);
            await store.WriteAsync(
                Record(id: "named"),
                TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", "test-token");

            var sessionsJson = await client.GetStringAsync(
                "/api/sessions",
                TestContext.Current.CancellationToken);

            // The bucket is listed under a key that cannot be mistaken for an identifier.
            Assert.Contains(RunesvanerQueryFilter.NoSessionKey, sessionsJson, StringComparison.Ordinal);

            var key = Uri.EscapeDataString(RunesvanerQueryFilter.NoSessionKey);
            var filteredJson = await client.GetStringAsync(
                "/api/requests?session=" + key,
                TestContext.Current.CancellationToken);

            // Before this, the row the list showed selected nothing and the table came back empty.
            Assert.Contains("\"requestId\":\"anon-1\"", filteredJson, StringComparison.Ordinal);
            Assert.Contains("\"requestId\":\"anon-2\"", filteredJson, StringComparison.Ordinal);
            Assert.DoesNotContain("named", filteredJson, StringComparison.Ordinal);

            var namedJson = await client.GetStringAsync(
                "/api/requests?session=studio-session",
                TestContext.Current.CancellationToken);

            Assert.Contains("\"requestId\":\"named\"", namedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("anon-1", namedJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task Health_SaysHowTheCaptureWasOpened()
    {
        // "No records" and "I could not safely read your file" look the same in a UI unless the endpoint states
        // which of them happened. Studio claims it does not write to the capture (docs/05 §10), so the claim has
        // to be visible rather than implied by the absence of a write.
        var dataPath = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-studio-openmode",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(Record(), TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", "test-token");

            var health = await client.GetFromJsonAsync<HealthResponse>(
                "/api/health",
                TestContext.Current.CancellationToken);

            Assert.NotNull(health);
            Assert.Equal("read-only", health!.OpenMode);
            Assert.Empty(health.MissingDerivedColumns);

            // The case that actually risks a write: Studio asked to show a SQLite capture. A writable open here
            // would migrate the file - so the assertion is not "it works" but "it did not claim read-write".
            var sqlitePath = Path.Combine(
                Path.GetTempPath(),
                "runesvaner-studio-sqlite-openmode",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sqlitePath);

            try
            {
                var database = Path.Combine(sqlitePath, "runesvaner.db");

                using (var writer = new SqliteRunesvanerStore(database))
                {
                    await writer.WriteAsync(Record(), TestContext.Current.CancellationToken);
                    await writer.FlushAsync(TestContext.Current.CancellationToken);
                }

                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database)));

                using var sqliteFactory = new StudioFactory(sqlitePath);
                using var sqliteClient = sqliteFactory.CreateClient();
                sqliteClient.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", "test-token");

                var sqliteHealth = await sqliteClient.GetFromJsonAsync<HealthResponse>(
                    "/api/health",
                    TestContext.Current.CancellationToken);

                Assert.NotNull(sqliteHealth);
                Assert.Contains(sqliteHealth!.OpenMode, new[] { "read-only", "query-only" });

                var sessions = await sqliteClient.GetFromJsonAsync<List<object>>(
                    "/api/sessions",
                    TestContext.Current.CancellationToken);
                Assert.NotEmpty(sessions!);

                Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database))));
            }
            finally
            {
                Directory.Delete(sqlitePath, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private sealed record CostRow(
        string Provider,
        string Model,
        int Requests,
        int Priced,
        int Partial,
        int Unknown,
        decimal Total);

    private sealed record HealthResponse(
        int SkippedRecords,
        string SkippedDetail,
        string OpenMode,
        string[] MissingDerivedColumns);

    private sealed record ChildRow(string RequestId, string Operation, long DurationUs);

    private sealed record RequestRow(string RequestId, string? ParentRequestId, string Operation);

    private static DateTimeOffset StartUtc(string id)
        => new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)
            .AddSeconds(id switch { "child-early" => 1, "child-late" => 2, _ => 0 });

    private static RunesvanerRequestRecord Record(
        string? parent = null,
        string id = "studio-1",
        string? sessionId = "studio-session")
        => new(
            "runesvaner.request.v1",
            id,
            "Rag",
            "sample-rag",
            "echo-1",
            null,
            // A fixed start, shifted by identifier so child ordering is deterministic rather than depending on
            // how quickly the writes happen to run.
            StartUtc(id),
            1_000,
            null,
            "Ok",
            new RunesvanerUsage(128, 24, 96, null, UsageSource.Estimated),
            new[]
            {
                new RunesvanerSegment(SegmentKind.Embedding, 0, 400, false, SegmentMeasurement.Stopwatch),
                new RunesvanerSegment(SegmentKind.VectorSearch, 400, 200, false, SegmentMeasurement.Stopwatch),
                new RunesvanerSegment(SegmentKind.Generation, 600, 400, false, SegmentMeasurement.Stopwatch)
            },
            new Dictionary<string, string> { ["feature"] = "rag.sample" },
            new CostBreakdown("USD", 0.0000032m, 0.00000096m, 0.0000048m, 0m, 0.000009m, CostStatus.Known, "test-1"),
            SessionId: sessionId,
            ParentRequestId: parent);
}