using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.VectorData;

namespace Runesvaner.VectorData;

/// <summary>VectorData search decorator that records retrieval latency, collection, and top_k.</summary>
public sealed class RunesvanerVectorSearchable<TRecord> : IVectorSearchable<TRecord>
    where TRecord : class
{
    private readonly IVectorSearchable<TRecord> _inner;
    private readonly IRunesvanerRecorder _recorder;
    private readonly string _collectionName;
    private readonly string? _provider;
    private readonly string? _endpoint;
    private readonly IReadOnlyDictionary<string, string>? _tags;

    /// <summary>Creates a recording decorator around a vector searchable collection.</summary>
    /// <param name="inner">The searchable collection being wrapped.</param>
    /// <param name="recorder">Recorder that opens each retrieval scope.</param>
    /// <param name="collectionName">Collection name, stored as the <c>vector.collection</c> tag.</param>
    /// <param name="provider">Provider recorded with each retrieval.</param>
    /// <param name="endpoint">
    /// Endpoint recorded with each retrieval. The query and fragment are discarded before storage, so a signed
    /// store URL (shared access signatures in particular) cannot become a captured value.
    /// </param>
    /// <param name="tags">
    /// Attribution applied to every retrieval through this decorator - feature, prompt version, tenant, user, and
    /// <c>runesvaner.tag.*</c> keys, resolved by the same rules as the chat and embedding paths.
    /// </param>
    /// <remarks>
    /// <c>VectorSearchOptions&lt;TRecord&gt;</c> exposes Filter, VectorProperty, Skip, IncludeVectors, and
    /// ScoreThreshold and nothing else: there is no per-call attribute bag in the shipped abstractions, so this
    /// configuration is the only channel a retrieval has for attribution. Wiring one would mean inventing a
    /// side channel no other consumer of the collection would populate (issue #53).
    /// </remarks>
    public RunesvanerVectorSearchable(
        IVectorSearchable<TRecord> inner,
        IRunesvanerRecorder recorder,
        string collectionName,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _collectionName = collectionName ?? throw new ArgumentNullException(nameof(collectionName));
        _provider = provider;
        _endpoint = endpoint;
        _tags = tags;
    }

    /// <summary>Searches the collection and records retrieval latency and search options.</summary>
    public async IAsyncEnumerable<VectorSearchResult<TRecord>> SearchAsync<TVector>(
        TVector vector,
        int top,
        VectorSearchOptions<TRecord>? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TVector : notnull
    {
        var results = _inner.SearchAsync(vector, top, options, cancellationToken);

        if (!_recorder.IsEnabled || RunesvanerRequestContext.IsActive)
        {
            await foreach (var result in results.ConfigureAwait(false))
            {
                yield return result;
            }

            yield break;
        }

        // Attribution is resolved per retrieval rather than cached: it is cheap, and it keeps the reserved-key
        // handling (salted tenant and user hashes, endpoint normalization) in the one place that defines it.
        var attribution = RunesvanerAttribution.Resolve(_provider, _endpoint, _tags);
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);

        if (attribution.Tags is { } configured)
        {
            foreach (var tag in configured)
            {
                tags[tag.Key] = tag.Value;
            }
        }

        // The measured facts are written last, so a configured tag that happens to share one of these names
        // cannot make a retrieval claim a top_k it did not use.
        tags["vector.collection"] = _collectionName;
        tags["vector.top_k"] = top.ToString(CultureInfo.InvariantCulture);

        if (options?.Skip is { } skip)
        {
            tags["vector.skip"] = skip.ToString(CultureInfo.InvariantCulture);
        }

        if (options?.ScoreThreshold is { } threshold)
        {
            tags["vector.score_threshold"] = threshold.ToString(CultureInfo.InvariantCulture);
        }

        if (options?.VectorProperty is { } vectorProperty)
        {
            tags["vector.property"] = vectorProperty.Body is MemberExpression member
                ? member.Member.Name
                : vectorProperty.ToString();
        }

        using var request = _recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.VectorSearch,
            attribution.Provider,
            null,
            attribution.Endpoint,
            tags));
        using var context = RunesvanerRequestContext.Begin(request);

        var started = Stopwatch.GetTimestamp();
        var count = 0;

        await using var enumerator = results.GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            VectorSearchResult<TRecord> result;

            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                result = enumerator.Current;
            }
            catch (OperationCanceledException exception)
            {
                request.Complete(new RunesvanerRequestResult(
                    RunesvanerCancellation.Classify(exception, cancellationToken),
                    Microseconds(Stopwatch.GetElapsedTime(started)),
                    null));
                throw;
            }
            catch (Exception)
            {
                request.Complete(new RunesvanerRequestResult(
                    RequestStatus.Error,
                    Microseconds(Stopwatch.GetElapsedTime(started)),
                    null));
                throw;
            }

            count++;
            yield return result;
        }

        var elapsed = Microseconds(Stopwatch.GetElapsedTime(started));

        // Returning nothing from a search is the most common cause of a confidently wrong answer, and
        // a top_k that was never met looks identical to a filled one without this count.
        tags["vector.hits"] = count.ToString(CultureInfo.InvariantCulture);

        request.RecordSegment(new RunesvanerSegment(
            SegmentKind.VectorSearch,
            0,
            elapsed,
            false,
            SegmentMeasurement.Stopwatch));

        request.Complete(new RunesvanerRequestResult(
            RequestStatus.Ok,
            elapsed,
            null));
    }

    /// <summary>Delegates service resolution to the inner collection.</summary>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => _inner.GetService(serviceType, serviceKey);

    private static long Microseconds(TimeSpan elapsed) => elapsed.Ticks / 10;
}