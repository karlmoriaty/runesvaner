using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

const int MaxParameterLength = 128;
const int DefaultPageSize = 100;
const int MaxPageSize = 1000;

var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
Directory.CreateDirectory(webRoot);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = webRoot
});

builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var app = builder.Build();

// An empty override must not disable authentication; docs/09-security-privacy.md §4.2.
var configuredToken = builder.Configuration["Studio:Token"]
    ?? Environment.GetEnvironmentVariable("RUNESVANER_STUDIO_TOKEN");
var token = string.IsNullOrWhiteSpace(configuredToken)
    ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
    : configuredToken;

var configuredDataPath = builder.Configuration["Studio:DataPath"]
    ?? Environment.GetEnvironmentVariable("RUNESVANER_DATA_PATH");
// A configured path is validated at startup, where the operator can read the message, rather than when a
// request first touches the store: Studio tightens permissions on this directory, and appsettings.json or an
// inherited RUNESVANER_DATA_PATH is not something the operator necessarily typed.
var dataPath = string.IsNullOrWhiteSpace(configuredDataPath)
    ? FindDataDirectory()
    : RunesvanerDataPath.Validate(configuredDataPath, "Studio:DataPath");

var databasePath = Path.Combine(dataPath, RunesvanerCaptureSources.DatabaseFileName);
var usedSqliteFallback = false;

// Records the reader refused to parse, counted by the bound they broke. A capture is an attachment someone
// emailed, so a subset that looks complete is the failure mode worth reporting (docs/09 §5).
var readAudit = new RunesvanerReadAudit();
IDisposable? ownedQueryStore = null;
IRunesvanerQueryStore queryStore;

// One resolver for Studio and the CLI, so the two cannot disagree about what a directory holds.
if (RunesvanerCaptureSources.HasSqliteDatabase(dataPath))
{
    try
    {
        // Studio reads. Opening this as a writer would migrate a capture it was only asked to show - a schema
        // version bump cannot be undone by whoever sent the file. 05 §10 is the Studio rule this honors; a capture
        // attached to a bug report is exactly the foreign file it speaks of.
        var sqliteStore = SqliteRunesvanerStore.OpenForReading(databasePath, readAudit);
        ownedQueryStore = sqliteStore;
        queryStore = sqliteStore;
    }
    catch (Exception exception)
    {
        // A corrupt or locked database must still be browsable through the interchange files.
        app.Logger.LogWarning(
            exception,
            "SQLite unavailable at {DatabasePath}; reading JSONL instead.",
            databasePath);
        queryStore = new JsonlRunesvanerQueryStore(dataPath, readAudit);
        usedSqliteFallback = true;
    }
}
else
{
    queryStore = new JsonlRunesvanerQueryStore(dataPath, readAudit);
}

if (ownedQueryStore is not null)
{
    app.Lifetime.ApplicationStopping.Register(ownedQueryStore.Dispose);
}

// Reported by whichever store was resolved. A third-party IRunesvanerQueryStore need not implement the
// disclosure, and the health endpoint then says "unknown" rather than implying a guarantee nobody made.
IRunesvanerOpenInfo? disclosure = queryStore as IRunesvanerOpenInfo;

app.Use(async (context, next) =>
{
    var response = context.Response;

    // docs/09-security-privacy.md §4.3: the page renders captured text, so lock the browser
    // down and never answer a cross-origin read.
    response.Headers.XContentTypeOptions = "nosniff";
    response.Headers.XFrameOptions = "DENY";
    response.Headers["Referrer-Policy"] = "no-referrer";
    response.Headers.ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
        + "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";

    if (!IsLoopbackRemote(context) || !IsAllowedHost(context.Request.Host))
    {
        response.StatusCode = StatusCodes.Status400BadRequest;
        await response.WriteAsync("Invalid Host header.");
        return;
    }

    if (!IsSameOrigin(context.Request.Headers.Origin.ToString()))
    {
        response.StatusCode = StatusCodes.Status403Forbidden;
        await response.WriteAsync("Cross-origin request rejected.");
        return;
    }

    if (context.Request.Path.StartsWithSegments("/api") &&
        !TokenMatches(context.Request.Headers.Authorization.ToString(), token))
    {
        response.StatusCode = StatusCodes.Status401Unauthorized;
        response.Headers.WWWAuthenticate = "Bearer";
        return;
    }

    await next();
});

app.MapGet("/api/health", () => Results.Ok(new
{
    status = "ok",
    version = ApplicationVersion(),
    records = "no-original-text-unless-captured",
    storage = queryStore.GetType().Name,
    capture = RunesvanerCaptureSources.Describe(dataPath),
    sqliteFallback = usedSqliteFallback,

    // What the attached store really honours. A custom store that ignores a predicate would otherwise show
    // up as a quietly wrong subset in the UI.
    capabilities = queryStore.Capabilities().ToString(),

    // How the capture was actually opened. read-only means nothing in the file changed; query-only means the
    // read-only attempt could not initialize the write-ahead log, so the engine refuses writes instead.
    openMode = disclosure?.OpenMode ?? "unknown",
    missingDerivedColumns = disclosure?.MissingDerivedColumns ?? Array.Empty<string>(),

    // What the reader threw away, counted by the bound each record broke. A cost figure or a request count
    // computed over a capture that lost rows is a number over a subset, and the UI has to be able to say so
    // rather than presenting a partial capture as the whole one.
    skippedRecords = readAudit.Rejected,
    skippedDetail = readAudit.ToString(),
}));

app.MapGet("/api/costs", async (CancellationToken cancellationToken) =>
{
    // A cost summary needs the whole capture, but it must not require holding the whole capture: records are
    // folded as they arrive, and a store that cannot stream is paged instead of asked for every row at once.
    var summaries = await RunesvanerCostAggregator.AggregateAsync(
        queryStore.ReadAllMatchingAsync(
            new RunesvanerQueryFilter { Limit = RunesvanerQueryFilter.Unbounded },
            cancellationToken),
        cancellationToken);

    return Results.Ok(summaries);
});

app.MapGet("/api/sessions", async (CancellationToken cancellationToken) =>
    Results.Ok(await queryStore.ReadSessionsAsync(cancellationToken)));

app.MapGet("/api/requests", async (
    int? limit,
    string? session,
    string? status,
    string? model,
    string? provider,
    string? application,
    string? environment,
    string? feature,
    string? tenantHash,
    string? traceId,
    string? parent,
    DateTimeOffset? from,
    DateTimeOffset? to,
    DateTimeOffset? afterStartedAt,
    string? afterId,
    CancellationToken cancellationToken) =>
{
    var filter = new RunesvanerQueryFilter
    {
        Limit = Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize),
        SessionId = Bounded(session),
        Status = Bounded(status),
        Model = Bounded(model),
        Provider = Bounded(provider),
        Application = Bounded(application),
        Environment = Bounded(environment),
        Feature = Bounded(feature),
        TenantHash = Bounded(tenantHash),
        TraceId = Bounded(traceId),
        ParentRequestId = Bounded(parent),
        FromUtc = from,
        ToUtc = to,
        AfterStartedAtUtc = afterStartedAt,
        AfterRequestId = Bounded(afterId),
    };

    var records = await queryStore.ReadRequestsAsync(filter, cancellationToken);

    var summaries = records.Select(record => new
    {
        record.RequestId,
        record.ParentRequestId,
        record.SessionId,
        record.Operation,
        record.Provider,
        Model = record.RequestModel ?? record.ResponseModel ?? "-",
        record.StartedAtUtc,
        record.DurationUs,
        record.TtftUs,
        record.Status,
        record.Application,
        record.Environment,
        record.TenantHash,
        TraceId = record.Trace.TraceId,
        record.Attempt,
        record.PossibleDuplicateBilling,
        Cost = record.Cost?.Total,
        CostStatus = record.Cost?.Status.ToString() ?? "None"
    });

    return Results.Ok(summaries);
});

app.MapGet("/api/requests/{requestId}", async (string requestId, CancellationToken cancellationToken) =>
{
    var record = await queryStore.GetRequestAsync(requestId, cancellationToken);
    return record is null ? Results.NotFound() : Results.Ok(record);
});

// One level of an agent tree, oldest child first: a step's waterfall reads as a timeline, and the newest-first
// ordering of /api/requests would reverse it. Callers that need the whole tree repeat the call per child.
app.MapGet("/api/requests/{requestId}/children", async (
    string requestId,
    int? limit,
    CancellationToken cancellationToken) =>
{
    var filter = new RunesvanerQueryFilter
    {
        Limit = Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize),
        ParentRequestId = Bounded(requestId),
    };

    if (string.IsNullOrEmpty(filter.ParentRequestId))
    {
        return Results.BadRequest("A request identifier is required.");
    }

    // A store that cannot filter by parent would return whatever it likes here; refusing is the honest
    // answer, because a partial tree rendered as complete is worse than an explicit "unavailable".
    if (!queryStore.Capabilities().HasFlag(RunesvanerQueryCapabilities.Filtering))
    {
        return Results.Json(
            new
            {
                error = "The attached store does not declare Filtering, so child requests cannot be queried reliably.",
            },
            statusCode: StatusCodes.Status501NotImplemented);
    }

    var children = await queryStore.ReadRequestsAsync(filter, cancellationToken);

    return Results.Ok(children
        .OrderBy(child => child.StartedAtUtc)
        .ThenBy(child => child.RequestId, StringComparer.Ordinal)
        .Select(child => new
        {
            child.RequestId,
            child.Operation,
            child.Provider,
            Model = child.RequestModel ?? child.ResponseModel ?? "-",
            child.StartedAtUtc,
            child.DurationUs,
            child.Status,
            Segments = child.Segments.Select(segment => new { segment.Kind, segment.StartOffsetUs, segment.DurationUs }),
        }));
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapFallbackToFile("index.html");

app.Lifetime.ApplicationStarted.Register(() =>
{
    var url = app.Urls.FirstOrDefault() ?? "http://127.0.0.1";
    Console.WriteLine($"Runesvaner Studio: {url}/?token={token}");
});

app.Run();

static string FindDataDirectory()
{
    var directory = new DirectoryInfo(Directory.GetCurrentDirectory());

    while (directory is not null)
    {
        var candidate = Path.Combine(directory.FullName, ".runesvaner");
        if (Directory.Exists(candidate))
        {
            return candidate;
        }

        directory = directory.Parent;
    }

    return Path.Combine(Directory.GetCurrentDirectory(), ".runesvaner");
}

static string ApplicationVersion()
    => typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0] ?? "0.0.0";

static string? Bounded(string? value)
    => string.IsNullOrWhiteSpace(value) || value.Length > MaxParameterLength ? null : value;

static bool IsLoopbackRemote(HttpContext context)
{
    var remote = context.Connection.RemoteIpAddress;

    // TestServer hosts leave the address unset; a real socket must be loopback.
    return remote is null || IPAddress.IsLoopback(remote);
}

static bool IsAllowedHost(HostString host)
    => string.Equals(host.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host.Host, "::1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host.Host, "[::1]", StringComparison.OrdinalIgnoreCase);

static bool IsSameOrigin(string origin)
{
    if (string.IsNullOrEmpty(origin))
    {
        return true;
    }

    return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        IsAllowedHost(new HostString(uri.Host));
}

static bool TokenMatches(string authorization, string expected)
{
    const string Prefix = "Bearer ";
    if (!authorization.StartsWith(Prefix, StringComparison.Ordinal))
    {
        return false;
    }

    var supplied = Encoding.UTF8.GetBytes(authorization[Prefix.Length..]);
    var secret = Encoding.UTF8.GetBytes(expected);
    try
    {
        return CryptographicOperations.FixedTimeEquals(supplied, secret);
    }
    finally
    {
        CryptographicOperations.ZeroMemory(supplied);
        CryptographicOperations.ZeroMemory(secret);
    }
}

public partial class Program;
