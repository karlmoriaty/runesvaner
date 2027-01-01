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

        // Recognized keys are read the same way whether they arrived on the decorator or on the call. The prefix
        // rule in docs/07 says "the remainder becomes the tag name" without qualifying which bag it lives in, and
        // treating a constructor tag named runesvaner.tag.ticket as an opaque key would store a tag whose name is
        // a private path - while the identical key on a call produced "ticket". One reader, one meaning.
        void Apply(string? key, object? value, bool perCall)
        {
            switch (key)
            {
                case RunesvanerAttributionKeys.Provider when value is not null:
                    resolvedProvider = Value(value);
                    break;
                case RunesvanerAttributionKeys.Endpoint when value is not null:
                    resolvedEndpoint = Value(value);
                    break;
                case RunesvanerAttributionKeys.Feature when value is not null:
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags["feature"] = Value(value);
                    break;
                case RunesvanerAttributionKeys.PromptVersion when value is not null:
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags["prompt_version"] = Value(value);
                    break;
                // Tenant and user are kept under their reserved names so the recorder can replace them with
                // salted hashes; the raw values must never reach storage.
                case RunesvanerAttributionKeys.Tenant when value is not null:
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags[RunesvanerAttributionKeys.Tenant] = Value(value);
                    break;
                case RunesvanerAttributionKeys.UserId when value is not null:
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags[RunesvanerAttributionKeys.UserId] = Value(value);
                    break;
                case var prefixed when prefixed is not null
                    && prefixed.StartsWith(RunesvanerAttributionKeys.TagPrefix, StringComparison.Ordinal)
                    && prefixed.Length > RunesvanerAttributionKeys.TagPrefix.Length
                    && value is not null:
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags[prefixed[RunesvanerAttributionKeys.TagPrefix.Length..]] = Value(value);
                    break;
                case { Length: > 0 } plain when value is not null && !perCall:
                    // A decorator tag is written by the operator as the tag name they want, so it is kept as
                    // spelled. An unrecognized key in a per-call bag is NOT stored: option bags carry model
                    // parameters (temperature, max tokens, a provider's own routing hints), and letting any of
                    // them become a tag would widen tag cardinality per release of the SDK and could persist a
                    // value nobody intended to capture. Per-call attribution therefore goes through the reserved
                    // keys above.
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags[plain] = Value(value);
                    break;
                default:
                    break;
            }
        }

        if (defaults is not null)
        {
            foreach (var entry in defaults)
            {
                Apply(entry.Key, entry.Value, perCall: false);
            }
        }

        if (additionalProperties is not null)
        {
            foreach (var property in additionalProperties)
            {
                Apply(property.Key, property.Value, perCall: true);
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
