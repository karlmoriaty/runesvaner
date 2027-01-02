using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>The in-process store that ships in the core package.</summary>
public sealed class InMemoryQueryStoreConformanceTests
{
    private static readonly QueryStoreBackend Backend = New();

    private static QueryStoreBackend New() => new()
    {
        Name = "in-memory",
        OpenAsync = async records =>
        {
            var store = new InMemoryRunesvanerStore();

            foreach (var record in records)
            {
                await store.WriteAsync(record, TestContext.Current.CancellationToken);
            }

            return IDisposableStore.Create(store);
        },
    };

    [Fact]
    public Task UnboundedReadReturnsEverythingInOrder()
        => QueryStoreConformanceChecks.UnboundedReadReturnsEverythingInOrderAsync(Backend);

    [Fact]
    public Task LimitIsHonoured() => QueryStoreConformanceChecks.LimitIsHonouredAsync(Backend);

    [Fact]
    public Task PredicatesMatchTheContract() => QueryStoreConformanceChecks.PredicatesMatchTheContractAsync(Backend);

    [Fact]
    public Task SessionlessBucketRoundTrips() => QueryStoreConformanceChecks.SessionlessBucketRoundTripsAsync(Backend);

    [Fact]
    public Task CursorPagesWithoutGapsOrOverlap()
        => QueryStoreConformanceChecks.CursorPagesWithoutGapsOrOverlapAsync(Backend);

    [Fact]
    public Task DeclaredCostFilteringIsHonoured()
        => QueryStoreConformanceChecks.DeclaredCostFilteringIsHonouredAsync(Backend);

    [Fact]
    public Task DeclaredStreamingAgreesWithBatchRead()
        => QueryStoreConformanceChecks.DeclaredStreamingAgreesWithBatchReadAsync(Backend);

    [Fact]
    public Task GetRequestAgreesWithReadRequests()
        => QueryStoreConformanceChecks.GetRequestAgreesWithReadRequestsAsync(Backend);

    [Fact]
    public Task SessionsMatchTheAggregator() => QueryStoreConformanceChecks.SessionsMatchTheAggregatorAsync(Backend);

    [Fact]
    public Task CapabilitiesAreDeclared()
        => QueryStoreConformanceChecks.UnlabelledStoreDeclaresOnlyFilteringAsync(Backend, labelled: true);
}

/// <summary>The SQLite backend, read the way a tool reads it: through a read-only handle.</summary>
public sealed class SqliteQueryStoreConformanceTests
{
    private static readonly QueryStoreBackend Backend = new()
    {
        Name = "sqlite",
        Persists = true,
        FileBacked = true,
        OpenAsync = async records =>
        {
            var path = System.IO.Path.Combine(CreateDirectory(), "runesvaner.db");

            using (var writer = new SqliteRunesvanerStore(path))
            {
                foreach (var record in records)
                {
                    await writer.WriteAsync(record, TestContext.Current.CancellationToken);
                }

                await writer.FlushAsync(TestContext.Current.CancellationToken);
            }

            // OpenForReading is what Studio and the CLI use, so that is the object under test rather than the
            // writer that happened to create the file.
            return IDisposableStore.Create(SqliteRunesvanerStore.OpenForReading(path), path: path);
        },

        ReopenAsync = path => Task.FromResult<IDisposableStore>(
            IDisposableStore.Create(SqliteRunesvanerStore.OpenForReading(path), path: path)),
    };

    [Fact]
    public Task UnboundedReadReturnsEverythingInOrder()
        => QueryStoreConformanceChecks.UnboundedReadReturnsEverythingInOrderAsync(Backend);

    [Fact]
    public Task LimitIsHonoured() => QueryStoreConformanceChecks.LimitIsHonouredAsync(Backend);

    [Fact]
    public Task PredicatesMatchTheContract() => QueryStoreConformanceChecks.PredicatesMatchTheContractAsync(Backend);

    [Fact]
    public Task SessionlessBucketRoundTrips() => QueryStoreConformanceChecks.SessionlessBucketRoundTripsAsync(Backend);

    [Fact]
    public Task CursorPagesWithoutGapsOrOverlap()
        => QueryStoreConformanceChecks.CursorPagesWithoutGapsOrOverlapAsync(Backend);

    [Fact]
    public Task DeclaredCostFilteringIsHonoured()
        => QueryStoreConformanceChecks.DeclaredCostFilteringIsHonouredAsync(Backend);

    [Fact]
    public Task DeclaredStreamingAgreesWithBatchRead()
        => QueryStoreConformanceChecks.DeclaredStreamingAgreesWithBatchReadAsync(Backend);

    [Fact]
    public Task GetRequestAgreesWithReadRequests()
        => QueryStoreConformanceChecks.GetRequestAgreesWithReadRequestsAsync(Backend);

    [Fact]
    public Task SessionsMatchTheAggregator() => QueryStoreConformanceChecks.SessionsMatchTheAggregatorAsync(Backend);

    [Fact]
    public Task ReopeningKeepsRecordsReadable()
        => QueryStoreConformanceChecks.ReopeningKeepsRecordsReadableAsync(Backend);

    [Fact]
    public Task ReadingDoesNotModifyTheCapture()
        => QueryStoreConformanceChecks.ReadingDoesNotModifyTheCaptureAsync(Backend);

    [Fact]
    public Task CapabilitiesAreDeclared()
        => QueryStoreConformanceChecks.UnlabelledStoreDeclaresOnlyFilteringAsync(Backend, labelled: true);

    private static string CreateDirectory()
    {
        var directory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "runesvaner-conformance-" + Guid.NewGuid().ToString("N"));

        System.IO.Directory.CreateDirectory(directory);
        return directory;
    }
}

/// <summary>The JSONL interchange backend.</summary>
public sealed class JsonlQueryStoreConformanceTests
{
    private static readonly QueryStoreBackend Backend = new()
    {
        Name = "jsonl",
        Persists = true,
        FileBacked = true,
        OpenAsync = async records =>
        {
            var directory = CreateDirectory();
            var writer = new JsonlRunesvanerStore(directory);

            foreach (var record in records)
            {
                await writer.WriteAsync(record, TestContext.Current.CancellationToken);
            }

            var sessionFile = System.IO.Directory
                .EnumerateFiles(System.IO.Path.Combine(directory, "sessions"), "*.jsonl")
                .OrderBy(name => name, StringComparer.Ordinal)
                .Last();

            // Path is the file a reader must not alter; Location is what the store is opened from - the capture
            // root, not the daily file inside it.
            return IDisposableStore.Create(
                new JsonlRunesvanerQueryStore(directory),
                path: sessionFile,
                location: directory);
        },

        ReopenAsync = location => Task.FromResult<IDisposableStore>(
            IDisposableStore.Create(
                new JsonlRunesvanerQueryStore(location),
                path: System.IO.Directory
                    .EnumerateFiles(System.IO.Path.Combine(location, "sessions"), "*.jsonl")
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .Last(),
                location: location)),
    };

    [Fact]
    public Task UnboundedReadReturnsEverythingInOrder()
        => QueryStoreConformanceChecks.UnboundedReadReturnsEverythingInOrderAsync(Backend);

    [Fact]
    public Task LimitIsHonoured() => QueryStoreConformanceChecks.LimitIsHonouredAsync(Backend);

    [Fact]
    public Task PredicatesMatchTheContract() => QueryStoreConformanceChecks.PredicatesMatchTheContractAsync(Backend);

    [Fact]
    public Task SessionlessBucketRoundTrips() => QueryStoreConformanceChecks.SessionlessBucketRoundTripsAsync(Backend);

    [Fact]
    public Task CursorPagesWithoutGapsOrOverlap()
        => QueryStoreConformanceChecks.CursorPagesWithoutGapsOrOverlapAsync(Backend);

    [Fact]
    public Task DeclaredCostFilteringIsHonoured()
        => QueryStoreConformanceChecks.DeclaredCostFilteringIsHonouredAsync(Backend);

    [Fact]
    public Task DeclaredStreamingAgreesWithBatchRead()
        => QueryStoreConformanceChecks.DeclaredStreamingAgreesWithBatchReadAsync(Backend);

    [Fact]
    public Task GetRequestAgreesWithReadRequests()
        => QueryStoreConformanceChecks.GetRequestAgreesWithReadRequestsAsync(Backend);

    [Fact]
    public Task SessionsMatchTheAggregator() => QueryStoreConformanceChecks.SessionsMatchTheAggregatorAsync(Backend);

    [Fact]
    public Task ReopeningKeepsRecordsReadable()
        => QueryStoreConformanceChecks.ReopeningKeepsRecordsReadableAsync(Backend);

    [Fact]
    public Task ReadingDoesNotModifyTheCapture()
        => QueryStoreConformanceChecks.ReadingDoesNotModifyTheCaptureAsync(Backend);

    [Fact]
    public Task CapabilitiesAreDeclared()
        => QueryStoreConformanceChecks.UnlabelledStoreDeclaresOnlyFilteringAsync(Backend, labelled: true);

    private static string CreateDirectory()
    {
        var directory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "runesvaner-jsonl-conformance-" + Guid.NewGuid().ToString("N"));

        System.IO.Directory.CreateDirectory(directory);
        return directory;
    }
}

/// <summary>A store that implements only the mandatory members, as an outside integration would.</summary>
public sealed class MinimalExternalQueryStoreConformanceTests
{
    private static readonly QueryStoreBackend Backend = new()
    {
        Name = "minimal-external",
        OpenAsync = records => Task.FromResult<IDisposableStore>(
            IDisposableStore.Create(new MinimalExternalQueryStore(records))),
    };

    [Fact]
    public Task UnboundedReadReturnsEverythingInOrder()
        => QueryStoreConformanceChecks.UnboundedReadReturnsEverythingInOrderAsync(Backend);

    [Fact]
    public Task LimitIsHonoured() => QueryStoreConformanceChecks.LimitIsHonouredAsync(Backend);

    [Fact]
    public Task PredicatesMatchTheContract() => QueryStoreConformanceChecks.PredicatesMatchTheContractAsync(Backend);

    [Fact]
    public Task SessionlessBucketRoundTrips() => QueryStoreConformanceChecks.SessionlessBucketRoundTripsAsync(Backend);

    [Fact]
    public Task CursorPagesWithoutGapsOrOverlap()
        => QueryStoreConformanceChecks.CursorPagesWithoutGapsOrOverlapAsync(Backend);

    [Fact]
    public Task DeclaredCostFilteringIsHonoured()
        => QueryStoreConformanceChecks.DeclaredCostFilteringIsHonouredAsync(Backend);

    [Fact]
    public Task GetRequestAgreesWithReadRequests()
        => QueryStoreConformanceChecks.GetRequestAgreesWithReadRequestsAsync(Backend);

    [Fact]
    public Task SessionsMatchTheAggregator() => QueryStoreConformanceChecks.SessionsMatchTheAggregatorAsync(Backend);

    /// <summary>
    /// The point of this backend: with no capability declaration, the default is filtering alone, and the
    /// filtered read still has to work because it arrives as a default interface member.
    /// </summary>
    [Fact]
    public Task CapabilitiesAreDeclared()
        => QueryStoreConformanceChecks.UnlabelledStoreDeclaresOnlyFilteringAsync(Backend, labelled: false);
}
