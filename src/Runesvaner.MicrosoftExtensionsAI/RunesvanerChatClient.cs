using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;

namespace Runesvaner.MicrosoftExtensionsAI;

/// <summary>Microsoft.Extensions.AI chat decorator that records latency, usage, and streaming metrics.</summary>
public sealed class RunesvanerChatClient : IChatClient
{
    private readonly IChatClient _inner;
    private readonly IRunesvanerRecorder _recorder;
    private readonly RunesvanerContentPolicy _content;
    private readonly bool _recordNested;
    private readonly string? _provider;
    private readonly string? _endpoint;
    private readonly IReadOnlyDictionary<string, string>? _tags;
    private readonly IRunesvanerTokenEstimator? _estimator;
    private readonly MultimodalUsageMode _multimodal;

    /// <summary>Creates a recording decorator around an inner chat client.</summary>
    /// <param name="inner">The client to call.</param>
    /// <param name="recorder">The recorder that opens each request scope.</param>
    /// <param name="contentCapture">How much prompt and completion text to store.</param>
    /// <param name="content">
    /// Full content policy: mode, redactor, length bound, and hash salt. When supplied it wins over
    /// <paramref name="contentCapture"/>; when omitted the mode is used with the default safeguards, which
    /// scrub recognized secrets and bound the stored length.
    /// </param>
    /// <param name="recordNested">Whether to record a call that is already inside a scope.</param>
    /// <param name="estimator">
    /// Estimates token counts the provider omitted. Null keeps provider usage as the only source.
    /// </param>
    /// <param name="provider">
    /// Provider used for price lookup. A call may override it through
    /// <c>ChatOptions.AdditionalProperties</c> with <see cref="RunesvanerAttributionKeys.Provider"/>.
    /// </param>
    /// <param name="endpoint">Endpoint recorded with each call, stripped of its query.</param>
    /// <param name="tags">Tags attached to every recorded call.</param>
    /// <param name="multimodal">How much multimodal usage to read out of the provider report.</param>
    public RunesvanerChatClient(
        IChatClient inner,
        IRunesvanerRecorder recorder,
        ContentCaptureMode contentCapture = ContentCaptureMode.None,
        bool recordNested = false,
        IRunesvanerTokenEstimator? estimator = null,
        string? provider = null,
        string? endpoint = null,
        IReadOnlyDictionary<string, string>? tags = null,
        MultimodalUsageMode multimodal = MultimodalUsageMode.AdditionalCounts,
        RunesvanerContentPolicy? content = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _content = content ?? RunesvanerContentPolicy.For(contentCapture);
        _recordNested = recordNested;
        _provider = provider;
        _endpoint = endpoint;
        _tags = tags;
        _estimator = estimator;
        _multimodal = multimodal;
    }

    /// <summary>Sends a non-streaming chat request and records it.</summary>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!_recorder.IsEnabled || (!_recordNested && RunesvanerRequestContext.IsActive))
        {
            return await _inner.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        // Measuring token counts needs the prompt length even when no text is stored, so the scope of
        // the materialization follows whichever of the two is on.
        var capture = _content.Mode != ContentCaptureMode.None;
        var measure = capture || _estimator is not null;
        var requestMessages = measure ? Materialize(messages) : messages;
        var prompt = measure ? PromptText(requestMessages) : null;
        var attribution = RunesvanerAttribution.Resolve(_provider, _endpoint, _tags, options?.AdditionalProperties);

        using var request = _recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            attribution.Provider,
            options?.ModelId,
            attribution.Endpoint,
            attribution.Tags));
        using var context = RunesvanerRequestContext.Begin(request);

        var started = Stopwatch.GetTimestamp();

        try
        {
            var response = await _inner.GetResponseAsync(requestMessages, options, cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(started);

            if (capture && prompt is not null)
            {
                if (_content.Capture(prompt, response.Text ?? string.Empty) is { } captured)
                {
                    request.RecordContent(captured);
                }
            }

            var usage = RunesvanerUsageEstimator.Fill(
                MapUsage(response.Usage, _multimodal),
                prompt,
                response.Text,
                _estimator);
            if (usage is { } measured)
            {
                request.RecordUsage(measured);
            }

            request.RecordSegment(new RunesvanerSegment(
                SegmentKind.Generation,
                0,
                Microseconds(elapsed),
                false,
                SegmentMeasurement.Stopwatch));

            // Which tools the model asked for belongs to latency analysis - a turn that requested three
            // calls spent its time running them.
            RecordToolNames(request, CollectToolNames(null, response.Messages.SelectMany(message => message.Contents)));

            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, Microseconds(elapsed), null, ResponseModel: response.ModelId));
            return response;
        }
        catch (OperationCanceledException)
        {
            if (prompt is not null)
            {
                if (_content.Capture(prompt, string.Empty) is { } captured)
                {
                    request.RecordContent(captured);
                }
            }

            request.Complete(new RunesvanerRequestResult(
                RequestStatus.Cancelled,
                Microseconds(Stopwatch.GetElapsedTime(started)),
                null));
            throw;
        }
        catch (Exception)
        {
            if (prompt is not null)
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

    /// <summary>Streams a chat response and records TTFT, inter-token latency, and usage.</summary>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_recorder.IsEnabled || (!_recordNested && RunesvanerRequestContext.IsActive))
        {
            await foreach (var update in _inner.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        var capture = _content.Mode != ContentCaptureMode.None;
        var measure = capture || _estimator is not null;
        var requestMessages = measure ? Materialize(messages) : messages;
        var prompt = measure ? PromptText(requestMessages) : null;
        var responseBuilder = measure ? new StringBuilder() : null;
        var attribution = RunesvanerAttribution.Resolve(_provider, _endpoint, _tags, options?.AdditionalProperties);

        using var request = _recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat,
            attribution.Provider,
            options?.ModelId,
            attribution.Endpoint,
            attribution.Tags));
        using var context = RunesvanerRequestContext.Begin(request);

        var started = Stopwatch.GetTimestamp();
        long? ttftUs = null;
        var chunkCount = 0;
        var textTimestamps = new List<long>(16);
        UsageDetails? usage = null;
        string? finishReason = null;
        List<string>? toolNames = null;

        await using var enumerator = _inner
            .GetStreamingResponseAsync(requestMessages, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            ChatResponseUpdate update;

            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                update = enumerator.Current;
            }
            catch (OperationCanceledException)
            {
                RecordUsage(request, usage, prompt, responseBuilder);
                RecordCapture(request, prompt, responseBuilder);
                RecordToolNames(request, toolNames);
                request.Complete(new RunesvanerRequestResult(
                    RequestStatus.Cancelled,
                    Microseconds(Stopwatch.GetElapsedTime(started)),
                    ttftUs,
                    Stream: BuildStats(
                        ttftUs,
                        textTimestamps,
                        chunkCount,
                        usage,
                        finishReason,
                        cancelled: true,
                        interrupted: false)));
                throw;
            }
            catch (Exception)
            {
                RecordUsage(request, usage, prompt, responseBuilder);
                RecordCapture(request, prompt, responseBuilder);
                RecordToolNames(request, toolNames);
                request.Complete(new RunesvanerRequestResult(
                    RequestStatus.Error,
                    Microseconds(Stopwatch.GetElapsedTime(started)),
                    ttftUs,
                    Stream: BuildStats(
                        ttftUs,
                        textTimestamps,
                        chunkCount,
                        usage,
                        finishReason,
                        cancelled: false,
                        interrupted: true)));
                throw;
            }

            chunkCount++;

            if (!string.IsNullOrEmpty(update.Text))
            {
                responseBuilder?.Append(update.Text);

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

            if (update.FinishReason is { } reason)
            {
                finishReason = reason.ToString();
            }

            foreach (var content in update.Contents)
            {
                if (content is UsageContent { Details: { } details })
                {
                    usage = details;
                }
            }

            toolNames = CollectToolNames(toolNames, update.Contents);

            yield return update;
        }

        RecordUsage(request, usage, prompt, responseBuilder);
        RecordCapture(request, prompt, responseBuilder);
        RecordToolNames(request, toolNames);
        request.Complete(new RunesvanerRequestResult(
            RequestStatus.Ok,
            Microseconds(Stopwatch.GetElapsedTime(started)),
            ttftUs,
            ResponseModel: options?.ModelId,
            Stream: BuildStats(
                ttftUs,
                textTimestamps,
                chunkCount,
                usage,
                finishReason,
                cancelled: false,
                interrupted: false)));
    }

    /// <summary>Delegates service resolution to the inner client.</summary>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => _inner.GetService(serviceType, serviceKey);

    /// <summary>Disposes the inner client.</summary>
    public void Dispose()
        => _inner.Dispose();

    private static List<string>? CollectToolNames(List<string>? names, IEnumerable<AIContent> contents)
    {
        foreach (var content in contents)
        {
            // InformationalOnly marks content the provider echoed for context rather than a call the
            // application is expected to run, so it is not counted as work asked for.
            if (content is FunctionCallContent { InformationalOnly: false, Name: { Length: > 0 } name })
            {
                (names ??= []).Add(name);
            }
        }

        return names;
    }

    private static void RecordToolNames(IRunesvanerRequest request, List<string>? names)
    {
        if (names is not { Count: > 0 })
        {
            return;
        }

        // Tool names identify application code rather than prompt text, so they are recorded even when text
        // capture is off. The count is what explains a turn's latency; the names are tags, not metric labels,
        // because their cardinality is unbounded (docs/06-observability-model.md §9.2).
        request.RecordTagIfSupported(
            "tool.requested.count",
            names.Count.ToString(CultureInfo.InvariantCulture));
        request.RecordTagIfSupported(
            "tool.requested.names",
            string.Join(',', names.Distinct(StringComparer.Ordinal)));
    }

    private static IReadOnlyList<ChatMessage> Materialize(IEnumerable<ChatMessage> messages)
        => messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

    private static string PromptText(IEnumerable<ChatMessage> messages)
        => string.Join("\n", messages.Select(message => message.Text ?? string.Empty));

    private void RecordCapture(IRunesvanerRequest request, string? prompt, StringBuilder? response)
    {
        if (_content.Mode == ContentCaptureMode.None || prompt is null)
        {
            return;
        }

        if (_content.Capture(prompt, response?.ToString() ?? string.Empty) is { } captured)
        {
            request.RecordContent(captured);
        }
    }

    // The typed audio counts are experimental in Microsoft.Extensions.AI (MEAI001). They are reached only
    // when the caller opts into ExperimentalTypedCounts, and reading them is harmless otherwise.
#pragma warning disable MEAI001
    private static RunesvanerUsage? MapUsage(UsageDetails? usage, MultimodalUsageMode mode)
        => usage is null
            ? null
            : new RunesvanerUsage(
                usage.InputTokenCount,
                usage.OutputTokenCount,
                usage.CachedInputTokenCount,
                usage.ReasoningTokenCount,
                UsageSource.Provider,
                RunesvanerMultimodalUsage.Extract(
                    usage.AdditionalCounts,
                    mode,
                    usage.InputAudioTokenCount,
                    usage.OutputAudioTokenCount));
#pragma warning restore MEAI001

    // The completion tail is measured here so a stream that never reported usage still yields a cost;
    // the builder holds no more text than the stream has produced so far.
    private void RecordUsage(
        IRunesvanerRequest request,
        UsageDetails? usage,
        string? prompt,
        StringBuilder? completion)
    {
        var merged = RunesvanerUsageEstimator.Fill(
            MapUsage(usage, _multimodal),
            prompt,
            completion?.ToString(),
            _estimator);

        if (merged is { } measured)
        {
            request.RecordUsage(measured);
        }
    }

    private static RunesvanerStreamStats BuildStats(
        long? ttftUs,
        List<long> textTimestamps,
        int chunkCount,
        UsageDetails? usage,
        string? finishReason,
        bool cancelled,
        bool interrupted)
    {
        var (p50, p95) = Intervals(textTimestamps);
        double? tokensPerSecond = null;

        if (usage?.OutputTokenCount is { } outputTokens && textTimestamps.Count >= 2)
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
            ItlEstimated: true,
            tokensPerSecond,
            cancelled,
            interrupted,
            finishReason);
    }

    private static (long? P50, long? P95) Intervals(List<long> timestamps)
    {
        if (timestamps.Count < 2)
        {
            return (null, null);
        }

        var gaps = new long[timestamps.Count - 1];
        for (var i = 0; i < gaps.Length; i++)
        {
            gaps[i] = timestamps[i + 1] - timestamps[i];
        }

        Array.Sort(gaps);
        return (Percentile(gaps, 0.50), Percentile(gaps, 0.95));
    }

    private static long Percentile(long[] sorted, double percentile)
    {
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static long Microseconds(TimeSpan elapsed) => elapsed.Ticks / 10;
}