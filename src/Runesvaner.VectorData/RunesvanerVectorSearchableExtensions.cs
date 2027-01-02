using Microsoft.Extensions.VectorData;

namespace Runesvaner.VectorData;

/// <summary>Extension methods for wrapping VectorData searchable collections.</summary>
public static class RunesvanerVectorSearchableExtensions
{
    /// <summary>Wraps a vector searchable collection with Runesvaner recording.</summary>
    /// <param name="inner">The searchable collection being wrapped.</param>
    /// <param name="recorder">Recorder that opens each retrieval scope.</param>
    /// <param name="collectionName">Collection name, stored as the <c>vector.collection</c> tag.</param>
    /// <param name="provider">Provider recorded with each retrieval.</param>
    /// <param name="endpoint">Endpoint recorded with each retrieval, without its query or fragment.</param>
    /// <param name="tags">
    /// Attribution applied to every retrieval - the same reserved keys the chat and embedding paths accept. A
    /// vector search has no per-call bag, so this is the only channel, and it is why the parameter exists.
    /// </param>
    public static IVectorSearchable<TRecord> AsRunesvaner<TRecord>(
        this IVectorSearchable<TRecord> inner,
        IRunesvanerRecorder recorder,
        string collectionName,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null)
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(collectionName);

        return new RunesvanerVectorSearchable<TRecord>(
            inner,
            recorder,
            collectionName,
            provider,
            endpoint,
            tags);
    }
}