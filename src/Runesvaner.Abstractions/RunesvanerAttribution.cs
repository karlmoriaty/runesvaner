namespace Runesvaner;

/// <summary>
/// Well-known keys that carry Runesvaner attribution through provider SDK option bags, such as
/// <c>ChatOptions.AdditionalProperties</c> and <c>PromptExecutionSettings.ExtensionData</c>.
/// </summary>
/// <remarks>
/// Values are converted with <see cref="object.ToString"/>, so pass strings. Unrecognized keys are
/// ignored. Keys prefixed with <see cref="TagPrefix"/> become tags of the same name without the
/// prefix, which lets callers add their own low-cardinality dimensions without a new API.
/// </remarks>
public static class RunesvanerAttributionKeys
{
    /// <summary>Overrides the provider used for price lookup.</summary>
    public const string Provider = "runesvaner.provider";

    /// <summary>Overrides the recorded endpoint; the query and fragment are always discarded.</summary>
    public const string Endpoint = "runesvaner.endpoint";

    /// <summary>Labeled as the <c>feature</c> tag, which budget thresholds group by.</summary>
    public const string Feature = "runesvaner.feature";

    /// <summary>Labeled as the <c>prompt_version</c> tag.</summary>
    public const string PromptVersion = "runesvaner.prompt_version";

    /// <summary>
    /// Tenant the call belongs to. The value is never stored as given: the recorder replaces it with a
    /// truncated, salted SHA-256 (docs/09-security-privacy.md §3.2), so a captured file cannot identify a
    /// customer by itself.
    /// </summary>
    public const string Tenant = "runesvaner.tenant";

    /// <summary>End user the call belongs to, hashed the same way as <see cref="Tenant"/>.</summary>
    public const string UserId = "runesvaner.user";

    /// <summary>Prefix for caller-defined tags; the remainder becomes the tag name.</summary>
    public const string TagPrefix = "runesvaner.tag.";
}

/// <summary>Attribution resolved for one request: provider, endpoint, and tags.</summary>
/// <param name="Provider">Provider name used for price lookup.</param>
/// <param name="Endpoint">Normalized endpoint recorded as the <c>endpoint</c> tag.</param>
/// <param name="Tags">Tags to attach to the request, or null when there is nothing to attach.</param>
public sealed record RunesvanerAttribution(
    string? Provider,
    string? Endpoint,
    IReadOnlyDictionary<string, string>? Tags)
{
    /// <summary>
    /// Resolves attribution from constructor defaults and a per-request option bag. Per-request
    /// values win, because one decorated client often serves several features or accounts.
    /// </summary>
    /// <param name="provider">Provider configured on the decorator.</param>
    /// <param name="endpoint">Endpoint configured on the decorator.</param>
    /// <param name="defaults">Tags configured on the decorator.</param>
    /// <param name="additionalProperties">
    /// The option bag of the call, such as <c>ChatOptions.AdditionalProperties</c>, or null.
    /// </param>
    /// <returns>The resolved attribution.</returns>
    public static RunesvanerAttribution Resolve(
        string? provider,
        string? endpoint,
        IReadOnlyDictionary<string, string>? defaults,
        IDictionary<string, object?>? additionalProperties = null)
    {
        var resolvedProvider = provider;
        var resolvedEndpoint = endpoint;
        Dictionary<string, string>? tags = null;

        if (defaults is not null)
        {
            tags = new Dictionary<string, string>(defaults, StringComparer.Ordinal);
        }

        if (additionalProperties is not null)
        {
            foreach (var property in additionalProperties)
            {
                switch (property.Key)
                {
                    case RunesvanerAttributionKeys.Provider when property.Value is not null:
                        resolvedProvider = Value(property.Value);
                        break;
                    case RunesvanerAttributionKeys.Endpoint when property.Value is not null:
                        resolvedEndpoint = Value(property.Value);
                        break;
                    case RunesvanerAttributionKeys.Feature when property.Value is not null:
                        tags ??= [];
                        tags["feature"] = Value(property.Value);
                        break;
                    case RunesvanerAttributionKeys.PromptVersion when property.Value is not null:
                        tags ??= [];
                        tags["prompt_version"] = Value(property.Value);
                        break;
                    // Tenant and user are kept under their reserved names so the recorder can replace them
                    // with salted hashes; the raw values must never reach storage.
                    case RunesvanerAttributionKeys.Tenant when property.Value is not null:
                        tags ??= [];
                        tags[RunesvanerAttributionKeys.Tenant] = Value(property.Value);
                        break;
                    case RunesvanerAttributionKeys.UserId when property.Value is not null:
                        tags ??= [];
                        tags[RunesvanerAttributionKeys.UserId] = Value(property.Value);
                        break;
                    case var key when key is not null &&
                        key.StartsWith(RunesvanerAttributionKeys.TagPrefix, StringComparison.Ordinal) &&
                        key.Length > RunesvanerAttributionKeys.TagPrefix.Length &&
                        property.Value is not null:
                        tags ??= [];
                        tags[key[RunesvanerAttributionKeys.TagPrefix.Length..]] = Value(property.Value);
                        break;
                    default:
                        break;
                }
            }
        }

        return new RunesvanerAttribution(resolvedProvider, NormalizeEndpoint(resolvedEndpoint), tags);
    }

    /// <summary>
    /// Resolves attribution from an option bag whose values are annotated as non-null, such as Semantic
    /// Kernel's <c>PromptExecutionSettings.ExtensionData</c>, applying exactly the same rules as
    /// <see cref="Resolve"/>.
    /// </summary>
    /// <param name="provider">Provider configured on the decorator.</param>
    /// <param name="endpoint">Endpoint configured on the decorator.</param>
    /// <param name="defaults">Tags configured on the decorator.</param>
    /// <param name="extensionData">The per-call bag, or null.</param>
    /// <returns>The resolved attribution.</returns>
    /// <remarks>
    /// The two bags differ by a nullability annotation and nothing else - at runtime they are the same
    /// constructed type, which is exactly why <see cref="Resolve"/> cannot grow a second overload for the second
    /// shape: the signatures would be indistinguishable. This entry point copies the pairs instead of aliasing
    /// the dictionary behind a reinterpreted view. Aliasing would be a one-allocation saving against a real
    /// hazard: the borrowed type permits writing a null into a bag whose owner promises never to contain one.
    /// An option bag is a handful of entries read once per call, so the copy is the cheaper side of that trade.
    /// </remarks>
    public static RunesvanerAttribution ResolveExtensionData(
        string? provider,
        string? endpoint,
        IReadOnlyDictionary<string, string>? defaults,
        IDictionary<string, object>? extensionData)
    {
        if (extensionData is null || extensionData.Count == 0)
        {
            return Resolve(provider, endpoint, defaults);
        }

        var pairs = new Dictionary<string, object?>(extensionData.Count, StringComparer.Ordinal);

        foreach (var entry in extensionData)
        {
            pairs[entry.Key] = entry.Value;
        }

        return Resolve(provider, endpoint, defaults, pairs);
    }

    /// <summary>
    /// Strips the query and fragment from an endpoint. URLs may carry keys and prompt data in their
    /// query string, so only the addressed resource is recorded (docs/09-security-privacy.md §6.2).
    /// </summary>
    /// <param name="endpoint">The endpoint to normalize, or null.</param>
    /// <returns>The scheme, authority, and path, without a trailing slash.</returns>
    public static string? NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var value = endpoint.Trim();
        var boundary = value.IndexOfAny(['?', '#']);
        if (boundary >= 0)
        {
            value = value[..boundary];
        }

        return value.TrimEnd('/');
    }

    private static string Value(object value) => value.ToString() ?? string.Empty;
}
