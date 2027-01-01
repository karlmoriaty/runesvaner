using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace Runesvaner.MicrosoftExtensionsAI;

/// <summary>IEmbeddingGenerator decorator that records batch size, dimensions, usage, and latency.</summary>
public sealed class RunesvanerEmbeddingGenerator
    : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _inner;
    private readonly IRunesvanerRecorder _recorder;
    private readonly string? _provider;
    private readonly string? _endpoint;
    private readonly IReadOnlyDictionary<string, string>? _tags;
    private readonly IRunesvanerTokenEstimator? _estimator;
    private readonly MultimodalUsageMode _multimodal;
    private readonly RunesvanerContentPolicy _content;

    /// <summary>Creates a recording decorator around an inner embedding generator.</summary>
    /// <param name="inner">The generator to call.</param>
    /// <param name="recorder">The recorder that opens each request scope.</param>
    /// <param name="provider">Provider used for price lookup.</param>
    /// <param name="endpoint">Endpoint recorded with each call, stripped of its query.</param>
    /// <param name="tags">Tags attached to every recorded call.</param>
    /// <param name="estimator">Estimates the input token count when the provider omits usage.</param>
    /// <param name="multimodal">How much multimodal usage to read from the provider report.</param>
    /// <param name="contentCapture">How much of the embedded text to capture; none by default.</param>
    /// <param name="content">Full content policy, overriding <paramref name="contentCapture"/>.</param>
    public RunesvanerEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        IRunesvanerRecorder recorder,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null,
        IRunesvanerTokenEstimator? estimator = null,
        MultimodalUsageMode multimodal = MultimodalUsageMode.AdditionalCounts,
        ContentCaptureMode contentCapture = ContentCaptureMode.None,
        RunesvanerContentPolicy? content = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _provider = provider;
        _endpoint = endpoint;
        _tags = tags;
        _estimator = estimator;
        _multimodal = multimodal;
        _content = content ?? RunesvanerContentPolicy.For(contentCapture);
    }

    /// <summary>Generates embeddings and records batch metadata and usage.</summary>
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // A RAG scope already owns the ambient request; recording the embedding as well would double
        // the ledger for one logical call.
        if (!_recorder.IsEnabled || RunesvanerRequestContext.IsActive)
        {
            return await _inner.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
        }

        var inputs = values as IReadOnlyCollection<string> ?? values.ToList();
        var tags = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["embedding.count"] = inputs.Count.ToString(CultureInfo.InvariantCulture)
        };

        if (_tags is not null)
        {
            foreach (var tag in _tags)
            {
                tags[tag.Key] = tag.Value;
            }
        }

        var attribution = RunesvanerAttribution.Resolve(
            _provider,
            _endpoint,
            tags,
            options?.AdditionalProperties);

        if (attribution.Tags is { } resolved)
        {
            tags.Clear();
            foreach (var tag in resolved)
            {
                tags[tag.Key] = tag.Value;
            }
        }

        // Embeddings are billed for the input, so the text has to be measured locally when the provider does
        // not report usage. The same joined text is what a content capture stores: one record per batch, in the
        // order the caller passed, so PromptLength below is the same quantity the usage estimate was derived
        // from rather than a second, unreconcilable measurement of it.
        var capture = _content.Mode != ContentCaptureMode.None;
        var inputText = _estimator is not null || capture ? string.Join("\n", inputs) : null;

        using var request = _recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Embeddings,
            attribution.Provider,
            options?.ModelId,
            attribution.Endpoint,
            tags));

        // Without the ambient context the HTTP handler cannot attribute connect and upload segments,
        // which is why an embedding call used to show a total duration and nothing else.
        using var context = RunesvanerRequestContext.Begin(request);

        // Recorded before the call, not after it: the batch worth looking at is the one that failed - an
        // embedding request rejected for a document that was too long, or for a rate limit, is exactly the case
        // where the caller needs to know what was sent. Nothing about the response is captured: an embedding is
        // a vector, and the dimensions already have a tag.
        if (capture && inputText is not null)
        {
            if (_content.Capture(inputText, null) is { } captured)
            {
                request.RecordContent(captured);
            }
        }

        var started = Stopwatch.GetTimestamp();

        try
        {
            var embeddings = await _inner
                .GenerateAsync(inputs, options, cancellationToken)
                .ConfigureAwait(false);
            var elapsed = Microseconds(Stopwatch.GetElapsedTime(started));

            var reported = embeddings.Usage;
            RunesvanerUsage? usage = reported is null
                ? null
                : new RunesvanerUsage(
                    reported.InputTokenCount,
                    reported.OutputTokenCount,
                    reported.CachedInputTokenCount,
                    reported.ReasoningTokenCount,
                    UsageSource.Provider,
                    RunesvanerMultimodalUsage.Extract(reported.AdditionalCounts, _multimodal));

            if (RunesvanerUsageEstimator.Fill(usage, inputText, null, _estimator) is { } measured)
            {
                request.RecordUsage(measured);
            }

            if (embeddings.Count > 0)
            {
                tags["embedding.dimensions"] = embeddings[0]
                    .Vector
                    .Length
                    .ToString(CultureInfo.InvariantCulture);
            }

            request.RecordSegment(new RunesvanerSegment(
                SegmentKind.Embedding,
                0,
                elapsed,
                false,
                SegmentMeasurement.Stopwatch));

            request.Complete(new RunesvanerRequestResult(
                RequestStatus.Ok,
                elapsed,
                null,
                ResponseModel: options?.ModelId));

            return embeddings;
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
    }

    /// <summary>Delegates service resolution to the inner generator.</summary>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => _inner.GetService(serviceType, serviceKey);

    /// <summary>Disposes the inner generator.</summary>
    public void Dispose()
        => _inner.Dispose();

    private static long Microseconds(TimeSpan elapsed) => elapsed.Ticks / 10;
}