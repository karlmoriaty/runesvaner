namespace Runesvaner;

/// <summary>Storage backend used by the default store factory.</summary>
public enum StorageMode
{
    /// <summary>JSON Lines files under the storage path.</summary>
    Jsonl,

    /// <summary>SQLite database at storage-path/runesvaner.db.</summary>
    Sqlite,

    /// <summary>In-process memory store.</summary>
    Memory
}

/// <summary>Configuration for recording, storage, pricing, privacy, and reliability.</summary>
public sealed class RunesvanerOptions
{
    /// <summary>Gets or sets whether collection is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the application name recorded with captures.</summary>
    public string ApplicationName { get; set; } = "";

    /// <summary>Gets or sets the environment name recorded with captures.</summary>
    public string Environment { get; set; } = "";

    /// <summary>Gets or sets the default provider used for price lookup.</summary>
    public string Provider { get; set; } = "";

    /// <summary>Gets or sets the default endpoint recorded with every request.</summary>
    /// <remarks>
    /// The query and fragment are discarded before storage; see
    /// <see cref="RunesvanerAttribution.NormalizeEndpoint"/>.
    /// </remarks>
    public string? Endpoint { get; set; }

    /// <summary>Gets or sets the estimator used for token counts the provider did not report.</summary>
    /// <remarks>
    /// Null keeps estimated usage off, so cost stays <c>Unknown</c> for providers that omit usage.
    /// Set <see cref="RunesvanerCharacterTokenEstimator.Shared"/> to price those requests from the
    /// text length and mark the record <c>estimated</c> or <c>mixed</c>.
    /// </remarks>
    public IRunesvanerTokenEstimator? TokenEstimator { get; set; }

    /// <summary>Gets or sets how much multimodal usage the integrations read from a provider report.</summary>
    /// <remarks>
    /// The default reads <c>UsageDetails.AdditionalCounts</c>, which is stable surface.
    /// <see cref="MultimodalUsageMode.ExperimentalTypedCounts"/> additionally reads the typed audio counts
    /// that Microsoft.Extensions.AI guards behind the experimental <c>MEAI001</c> diagnostic.
    /// </remarks>
    public MultimodalUsageMode MultimodalUsage { get; set; } = MultimodalUsageMode.AdditionalCounts;

    /// <summary>Gets or sets a fixed session identifier for all requests.</summary>
    public string? SessionId { get; set; }

    /// <summary>Gets or sets the salt mixed into tenant and user identifiers before hashing.</summary>
    /// <remarks>
    /// docs/09-security-privacy.md §3.2 requires a process-level salt stored in a 0600 configuration file and
    /// never exported. Until that file exists, leave this unset to get a random salt for the lifetime of the
    /// process: captures then cannot be joined across restarts by tenant, which is the safe failure. Set it
    /// explicitly when cross-restart correlation matters, and keep the value out of source control.
    /// </remarks>
    public string? IdentificationSalt { get; set; }

    /// <summary>Gets or sets the price table; defaults to the embedded verified snapshot.</summary>
    public PriceTable? PricingTable { get; set; } = RunesvanerPriceTableLoader.LoadBuiltIn();

    /// <summary>Gets or sets the storage backend used by AddRunesvaner().</summary>
    public StorageMode StorageMode { get; set; } = StorageMode.Sqlite;

    /// <summary>Gets or sets the data directory used by AddRunesvaner().</summary>
    public string StoragePath { get; set; } = ".runesvaner";

    /// <summary>
    /// Gets or sets a factory for the storage backend. When set it replaces the
    /// <see cref="StorageMode"/> switch entirely, which is how a Postgres, ClickHouse, or test-double store
    /// joins the pipeline without forking the library (docs/07-api-design.md §7).
    /// </summary>
    public Func<IServiceProvider, IRunesvanerStore>? StoreFactory { get; set; }

    /// <summary>
    /// Gets or sets a factory for the query side of the storage. Leave unset when the store itself implements
    /// <see cref="IRunesvanerQueryStore"/>; supply it when reads and writes live in different objects.
    /// </summary>
    public Func<IServiceProvider, IRunesvanerQueryStore>? QueryStoreFactory { get; set; }

    /// <summary>Gets or sets whether writes are funneled through the bounded background writer.</summary>
    public bool EnableBackgroundWriter { get; set; } = true;

    /// <summary>
    /// Gets or sets the background writer queue capacity. While persistence is failing, the writer's bounded
    /// in-memory buffer shares this bound, so a 30-second circuit-breaker window cannot grow memory without limit.
    /// </summary>
    public int BackgroundQueueCapacity { get; set; } = 4_096;

    /// <summary>Gets or sets how long shutdown waits for persistence before abandoning records.</summary>
    /// <remarks>
    /// Applies to the final drain of the background writer and to flushing the inner store. Records left
    /// behind are counted as dropped, so a short value trades completeness for a fast process exit.
    /// </remarks>
    public TimeSpan BackgroundDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets how much prompt and response content is captured.</summary>
    public ContentCaptureMode ContentCapture { get; set; } = ContentCaptureMode.None;

    /// <summary>
    /// Gets or sets the redactor applied to text stored in <see cref="ContentCaptureMode.Full"/>. Defaults to
    /// <see cref="RunesvanerSecretRedactor.Shared"/>: prompt text is user-authored and routinely contains
    /// pasted keys, and docs/09-security-privacy.md §3.4 forbids keys and cookies in anything the tool
    /// writes. Set to <c>null</c> only when preserving the exact bytes of a prompt outweighs that.
    /// </summary>
    public IRunesvanerContentRedactor? ContentRedactor { get; set; } = RunesvanerSecretRedactor.Shared;

    /// <summary>Gets or sets the maximum number of characters stored per captured text field.</summary>
    public int MaxCapturedCharacters { get; set; } = 8_192;

    /// <summary>
    /// Gets or sets the request header names to store.
    /// </summary>
    /// <remarks>
    /// Empty by default, and a name has to be listed to be stored (docs/09-security-privacy.md §3.3). Headers are
    /// where credentials, cookies and client identifiers live, so they are not something a diagnostic tool should
    /// collect because it happens to be able to. Names on the fixed denylist are refused even when listed here,
    /// and that refusal arrives as a startup error rather than as a header that silently never appears.
    /// Stored as tags named <c>header.request.&lt;name&gt;</c>; tags stay out of metric labels, so a custom header
    /// cannot multiply label cardinality.
    /// </remarks>
    public IReadOnlyList<string> CollectRequestHeaders { get; set; } = [];

    /// <summary>Gets or sets the response header names to store; same rules as <see cref="CollectRequestHeaders"/>.</summary>
    public IReadOnlyList<string> CollectResponseHeaders { get; set; } = [];

    /// <summary>Gets or sets how many collected headers may be stored for one request.</summary>
    public int MaxCapturedHeaders { get; set; } = 32;

    /// <summary>Gets or sets the stored length bound for a single header value.</summary>
    public int MaxHeaderValueLength { get; set; } = 512;

    /// <summary>
    /// Builds the content policy these options describe, so every decorator applies the same redactor, length
    /// bound, and hash salt that were configured once - a policy assembled per integration is a policy that
    /// drifts, and the salt in particular must be shared or two captures from one run cannot be correlated.
    /// </summary>
    /// <returns>The policy to hand to a decorator.</returns>
    public RunesvanerContentPolicy BuildContentPolicy()
        => new()
        {
            Mode = ContentCapture,
            Redactor = ContentRedactor,
            MaxCharacters = MaxCapturedCharacters,
            Salt = IdentificationSalt ?? RunesvanerIdentity.ProcessSalt,
        };

    /// <summary>
    /// Builds the header policy these options describe.
    /// </summary>
    /// <returns>A policy usable by the HTTP handler; empty options produce a policy that captures nothing.</returns>
    public RunesvanerHeaderPolicy BuildHeaderPolicy()
        => new(
            CollectRequestHeaders,
            CollectResponseHeaders,
            MaxCapturedHeaders,
            MaxHeaderValueLength,
            ContentRedactor);

    /// <summary>
    /// Gets or sets the retention window in days; zero disables time-based pruning.
    /// </summary>
    /// <remarks>
    /// The window is enforced at three moments: when a store is opened, periodically while it is written to, and
    /// whenever <c>PruneAsync</c> is called. Storage modes without a prune path (None, External) keep whatever the
    /// backend they delegate to keeps.
    /// </remarks>
    public int RetentionDays { get; set; }

    /// <summary>
    /// Gets or sets the maximum bytes of captured content to keep; zero disables size-based pruning.
    /// </summary>
    /// <remarks>
    /// The budget counts the bytes of stored content - the serialized record in file and database backends, an
    /// approximation per record in memory - because that is the quantity a prune can actually bring under a limit.
    /// It is not the number <c>ls -l</c> reports: pages, indexes, and a file's high-water mark all cost space around
    /// the content, so the physical file of a capture within budget can be larger than the number configured here.
    /// <para>
    /// Trimming keeps the newest records and stops at one record, so a budget smaller than a single capture cannot
    /// be met and never empties the store.
    /// </para>
    /// </remarks>
    public long MaxStorageBytes { get; set; }

    /// <summary>Gets or sets the head sampling rate between 0 and 1.</summary>
    public double SamplingRate { get; set; } = 1;

    /// <summary>Gets or sets the tail sampling policy applied after a request completes.</summary>
    public RunesvanerTailSamplingOptions TailSampling { get; set; } = new();

    /// <summary>Gets or sets the budget thresholds and alert callback.</summary>
    public RunesvanerBudgetOptions Budget { get; set; } = new();
}