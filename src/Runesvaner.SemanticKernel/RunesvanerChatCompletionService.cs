using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Runesvaner.SemanticKernel;

/// <summary>Semantic Kernel chat completion decorator that records latency and streaming signals.</summary>
public sealed class RunesvanerChatCompletionService : IChatCompletionService
{
    private static readonly string[] UsageMetadataKeys = ["Usage", "usage", "UsageDetails"];

    private readonly IChatCompletionService _inner;
    private readonly IRunesvanerRecorder _recorder;
    private readonly string? _provider;
    private readonly string? _endpoint;
    private readonly IReadOnlyDictionary<string, string>? _tags;
    private readonly RunesvanerContentPolicy _content;
    private readonly Func<object?, RunesvanerUsage?>? _usageExtractor;
    private readonly IRunesvanerTokenEstimator? _estimator;
    private readonly MultimodalUsageMode _multimodal;

    /// <summary>Creates a recording decorator around a Semantic Kernel chat completion service.</summary>
    /// <param name="inner">The service to call.</param>
    /// <param name="recorder">The recorder that opens each request scope.</param>
    /// <param name="provider">Provider used for price lookup.</param>
    /// <param name="endpoint">Endpoint recorded with each call, stripped of its query.</param>
    /// <param name="tags">Tags attached to every recorded call.</param>
    /// <param name="contentCapture">How much prompt and completion text to store.</param>
    /// <param name="content">
    /// Full content policy: mode, redactor, length bound, and hash salt. When supplied it wins over
    /// <paramref name="contentCapture"/>; when omitted the mode is used with the default safeguards.
    /// </param>
    /// <param name="usageExtractor">
    /// Reads usage from a connector specific metadata object. Semantic Kernel keeps model usage in the
    /// untyped <see cref="KernelContent.Metadata"/> bag, so connectors that do not report it as
    /// <see cref="UsageDetails"/> need this seam; it is called with each metadata value and returns null
    /// when the value carries no usage.
    /// </param>
    /// <param name="estimator">Estimates token counts the connector omitted.</param>
    /// <param name="multimodal">How much multimodal usage to read from the provider report.</param>
    public RunesvanerChatCompletionService(
        IChatCompletionService inner,
        IRunesvanerRecorder recorder,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null,
        ContentCaptureMode contentCapture = ContentCaptureMode.None,
        Func<object?, RunesvanerUsage?>? usageExtractor = null,
        IRunesvanerTokenEstimator? estimator = null,
        MultimodalUsageMode multimodal = MultimodalUsageMode.AdditionalCounts,
        RunesvanerContentPolicy? content = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _provider = provider;
        _endpoint = endpoint;
        _tags = tags;
        _content = content ?? RunesvanerContentPolicy.For(contentCapture);
        _usageExtractor = usageExtractor;
        _estimator = estimator;
        _multimodal = multimodal;
    }

    private RunesvanerRequestInfo Info(PromptExecutionSettings? executionSettings, ChatHistory chatHistory)
    {
        var defaults = _tags is null
            ? null
            : new Dictionary<string, string>(_tags, StringComparer.Ordinal);

        if (chatHistory.Count > 0)
        {
            // Chat history size separates a short lookup from a conversation with a long tail, which is
            // the cheapest explanation available for an input token spike.
            defaults ??= new Dictionary<string, string>(StringComparer.Ordinal);
            defaults["history.messages"] = chatHistory.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // A kernel configured per-call ExtensionData used to record nothing from it: the decorator took its
        // attribution from the constructor alone, because the bag's value annotation differs from the one
        // Resolve accepts and no overload can distinguish the two. ResolveExtensionData now reads it under the
        // same rules, so a function-level runesvaner.feature is a feature tag instead of a silent gap.
        var attribution = RunesvanerAttribution.ResolveExtensionData(
            _provider,
            _endpoint,
            defaults,
            executionSettings?.ExtensionData);

        return new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            attribution.Provider,
            executionSettings?.ModelId,
            attribution.Endpoint,
            attribution.Tags);
    }

    /// <summary>
    /// Reads usage from the metadata bags a response carries. Connectors differ on where they put it, so
    /// the first value that yields usage wins.
    /// </summary>
    private RunesvanerUsage? ExtractUsage(IEnumerable<IReadOnlyDictionary<string, object?>?> bags)
    {
        foreach (var bag in bags)
        {
            if (bag is not { Count: > 0 } metadata)
            {
                continue;
            }

            foreach (var key in UsageMetadataKeys)
            {
                if (!metadata.TryGetValue(key, out var value) || value is null)
                {
                    continue;
                }

                if (value is UsageDetails details)
                {
                    return new RunesvanerUsage(
                        details.InputTokenCount,
                        details.OutputTokenCount,
                        details.CachedInputTokenCount,
                        details.ReasoningTokenCount,
                        UsageSource.Provider,
                        RunesvanerMultimodalUsage.Extract(details.AdditionalCounts, _multimodal));
                }

                if (_usageExtractor?.Invoke(value) is { } extracted)
                {
                    return extracted;
                }
            }

            // Some connectors spread the counts over individual metadata keys.
            if (TryLong(metadata, "input_token_count", out var input) ||
                TryLong(metadata, "PromptTokens", out input))
            {
                _ = TryLong(metadata, "output_token_count", out var output) ||
                    TryLong(metadata, "CompletionTokens", out output);
                _ = TryLong(metadata, "cached_read_input_tokens", out var cached);

                return new RunesvanerUsage(input, output, cached, null, UsageSource.Provider);
            }
        }

        return null;
    }

    private static bool TryLong(IReadOnlyDictionary<string, object?> metadata, string key, out long value)
    {
        value = 0;

        if (!metadata.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case long l:
                value = l;
                return true;
            case int i:
                value = i;
                return true;
            case string text when long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private static string HistoryText(ChatHistory chatHistory)
    {
        var builder = new StringBuilder();

        foreach (var message in chatHistory)
        {
            if (!string.IsNullOrEmpty(message.Content))
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(message.Content);
            }
        }

        return builder.ToString();
    }

    /// <summary>Gets the attributes reported by the inner service.</summary>
    public IReadOnlyDictionary<string, object?> Attributes => _inner.Attributes;

    /// <summary>Sends a non-streaming chat request and records it.</summary>
    public async Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
        ChatHistory chatHistory,
        PromptExecutionSettings? executionSettings = null,
        Kernel? kernel = null,
        CancellationToken cancellationToken = default)
    {
        if (!_recorder.IsEnabled || RunesvanerRequestContext.IsActive)
        {
            return await _inner
                .GetChatMessageContentsAsync(chatHistory, executionSettings, kernel, cancellationToken)
                .ConfigureAwait(false);
        }

        var capture = _content.Mode != ContentCaptureMode.None;
        var measure = capture || _estimator is not null;
        var prompt = measure ? HistoryText(chatHistory) : null;

        using var request = _recorder.StartRequest(Info(executionSettings, chatHistory));
        using var context = RunesvanerRequestContext.Begin(request);

        var started = Stopwatch.GetTimestamp();

        try
        {
            var response = await _inner
                .GetChatMessageContentsAsync(chatHistory, executionSettings, kernel, cancellationToken)
                .ConfigureAwait(false);

            var elapsed = Stopwatch.GetElapsedTime(started);
            var durationUs = Microseconds(elapsed);
            var completion = string.Concat(response.Select(message => message.Content ?? string.Empty));

            if (capture && prompt is not null)
            {
                if (_content.Capture(prompt, completion) is { } captured)
                {
                    request.RecordContent(captured);
                }
            }

            var reported = ExtractUsage(response.Select(message => message.Metadata));
            if (RunesvanerUsageEstimator.Fill(reported, prompt, completion, _estimator) is { } usage)
            {
                request.RecordUsage(usage);
            }

            request.RecordSegment(new RunesvanerSegment(
                SegmentKind.Generation,
                0,
                durationUs,
                false,
                SegmentMeasurement.Stopwatch));

            request.Complete(new RunesvanerRequestResult(
                RequestStatus.Ok,
                durationUs,
                null,
                ResponseModel: response.FirstOrDefault()?.ModelId));

            return response;
        }
        catch (OperationCanceledException exception)
        {
            var status = RunesvanerCancellation.Classify(exception, cancellationToken);

            if (capture && prompt is not null)
            {
                if (_content.Capture(prompt, string.Empty) is { } captured)
                {
                    request.RecordContent(captured);
                }
            }

            request.Complete(new RunesvanerRequestResult(
                status,
                Microseconds(Stopwatch.GetElapsedTime(started)),
                null));
            throw;
        }
        catch (Exception)
        {
            if (capture && prompt is not null)
            {
                if (_content.Capture(prompt, string.Empty) is { } captured)
                {
                    request.RecordContent(captured);
                }
            }

            request.Complete(new RunesvanerRequestResult(
                RequestStatus.Error,
                Microseconds(Stopwatch.GetElapsedTime(started)),
                null));
            throw;
        }
    }

    /// <summary>Streams a chat response and records TTFT and chunk counts.</summary>
    public async IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
        ChatHistory chatHistory,
        PromptExecutionSettings? executionSettings = null,
        Kernel? kernel = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_recorder.IsEnabled || RunesvanerRequestContext.IsActive)
        {
            await foreach (var update in _inner
                               .GetStreamingChatMessageContentsAsync(
                                   chatHistory,
                                   executionSettings,
                                   kernel,
                                   cancellationToken)
                               .ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        var capture = _content.Mode != ContentCaptureMode.None;
        var measure = capture || _estimator is not null;
        var prompt = measure ? HistoryText(chatHistory) : null;
        var responseBuilder = measure ? new StringBuilder() : null;

        using var request = _recorder.StartRequest(Info(executionSettings, chatHistory));
        using var context = RunesvanerRequestContext.Begin(request);

        var started = Stopwatch.GetTimestamp();
        long? ttftUs = null;
        var chunkCount = 0;
        var textTimestamps = new List<long>(16);
        RunesvanerUsage? usage = null;
        string? finishReason = null;

        await using var enumerator = _inner
            .GetStreamingChatMessageContentsAsync(
                chatHistory,
                executionSettings,
                kernel,
                cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            StreamingChatMessageContent update;

            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                update = enumerator.Current;
            }
            catch (OperationCanceledException exception)
            {
                // A stream that ends on a deadline is not one the application stopped, and the difference is the
                // question being asked at 03:47.
                var timedOut = RunesvanerCancellation.Classify(exception, cancellationToken)
                    == RequestStatus.Timeout;

                Finish(started, request, prompt, responseBuilder, usage, ttftUs, textTimestamps, chunkCount,
                    finishReason,
                    timedOut ? RequestStatus.Timeout : RequestStatus.Cancelled,
                    cancelled: !timedOut,
                    interrupted: false);
                throw;
            }
            catch (Exception)
            {
                Finish(started, request, prompt, responseBuilder, usage, ttftUs, textTimestamps, chunkCount,
                    finishReason, RequestStatus.Error, cancelled: false, interrupted: true);
                throw;
            }

            chunkCount++;

            if (!string.IsNullOrEmpty(update.Content))
            {
                responseBuilder?.Append(update.Content);

                var nowUs = Microseconds(Stopwatch.GetElapsedTime(started));

                if (ttftUs is null)
                {
                    ttftUs = nowUs;
                    request.RecordSegment(new RunesvanerSegment(
                        SegmentKind.Ttft,
                        0,
                        ttftUs.Value,
                        false,
                        SegmentMeasurement.Stopwatch));
                }

                textTimestamps.Add(nowUs);
            }

            usage ??= ExtractUsage([update.Metadata]);

            if (update.Metadata is { } metadata &&
                metadata.TryGetValue("FinishReason", out var reason) &&
                reason is not null)
            {
                finishReason = reason.ToString();
            }

            yield return update;
        }

        Finish(started, request, prompt, responseBuilder, usage, ttftUs, textTimestamps, chunkCount,
            finishReason, RequestStatus.Ok, cancelled: false, interrupted: false);
    }


    /// <summary>
    /// Records the captured content, the usage with any estimated gaps filled, and the stream summary.
    /// </summary>
    private void Finish(
        long started,
        IRunesvanerRequest request,
        string? prompt,
        StringBuilder? responseBuilder,
        RunesvanerUsage? usage,
        long? ttftUs,
        List<long> textTimestamps,
        int chunkCount,
        string? finishReason,
        RequestStatus status,
        bool cancelled,
        bool interrupted)
    {
        var completion = responseBuilder?.ToString();

        if (_content.Mode != ContentCaptureMode.None && prompt is not null)
        {
            if (_content.Capture(prompt, completion ?? string.Empty) is { } captured)
            {
                request.RecordContent(captured);
            }
        }

        if (RunesvanerUsageEstimator.Fill(usage, prompt, completion, _estimator) is { } measured)
        {
            request.RecordUsage(measured);
        }

        request.Complete(new RunesvanerRequestResult(
            status,
            Microseconds(Stopwatch.GetElapsedTime(started)),
            ttftUs,
            Stream: BuildStats(ttftUs, textTimestamps, chunkCount, usage, finishReason, cancelled, interrupted)));
    }

    private static RunesvanerStreamStats BuildStats(
        long? ttftUs,
        List<long> textTimestamps,
        int chunkCount,
        RunesvanerUsage? usage,
        string? finishReason,
        bool cancelled,
        bool interrupted)
    {
        // A single text chunk has no spacing to measure, and claiming an estimated inter-token latency
        // for it would put a number on the waterfall that was never observed.
        var (p50, p95) = textTimestamps.Count >= 2 ? Intervals(textTimestamps) : (null, null);
        double? tokensPerSecond = null;

        if (usage?.OutputTokens is { } outputTokens && textTimestamps.Count >= 2)
        {
            var seconds = (textTimestamps[^1] - textTimestamps[0]) / 1_000_000.0;
            if (seconds > 0)
            {
                tokensPerSecond = outputTokens / seconds;
            }
        }

        return new RunesvanerStreamStats(
            ttftUs,
            null,
            chunkCount,
            p50,
            p95,
            ItlEstimated: p50 is not null || p95 is not null,
            tokensPerSecond,
            cancelled,
            interrupted,
            finishReason);
    }

    private static (long? P50, long? P95) Intervals(List<long> timestamps)
    {
        var gaps = new long[timestamps.Count - 1];
        for (var i = 0; i < gaps.Length; i++)
        {
            gaps[i] = timestamps[i + 1] - timestamps[i];
        }

        Array.Sort(gaps);
        return (Percentile(gaps, 0.50), Percentile(gaps, 0.95));
    }

    private static long? Percentile(long[] sorted, double percentile)
    {
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static long Microseconds(TimeSpan elapsed) => elapsed.Ticks / 10;
}