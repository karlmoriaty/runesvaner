using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the trace columns of docs/05-technical-design.md §9.2, the traceparent propagation of
/// docs/06-observability-model.md §13, and the identifier hashing of docs/09-security-privacy.md §3.2.
/// </summary>
public sealed class TraceCorrelationTests
{
    [Fact]
    public async Task RecordCapturesTheAmbientW3cIdentifiers()
    {
        using var listener = EnableTracing();
        using var source = new ActivitySource($"runesvaner.test.{Guid.NewGuid():N}");
        using var parent = source.StartActivity("outer");

        Assert.NotNull(parent);

        var (store, recorder) = NewRecorder();

        using (var request = recorder.StartRequest(Info()))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 2_000, null));
        }

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal(parent!.TraceId.ToHexString().ToLowerInvariant(), record.Trace.TraceId);
        Assert.Equal(parent.SpanId.ToHexString().ToLowerInvariant(), record.Trace.SpanId);

        // A root activity has no parent identifier, which must be stored as absent rather than zeros.
        Assert.Null(record.Trace.ParentId);

        // The join key has to survive the storage round trip.
        var json = JsonSerializer.Serialize(record, RunesvanerJsonContext.Default.RunesvanerRequestRecord);
        Assert.Contains(record.Trace.TraceId!, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordWithoutTracingStoresNoIdentifiers()
    {
        var (store, recorder) = NewRecorder();

        using (var request = recorder.StartRequest(Info()))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 2_000, null));
        }

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Null(record.Trace.TraceId);
        Assert.Null(record.Trace.SpanId);
        Assert.Null(record.Trace.ParentId);
    }

    [Fact]
    public async Task ApplicationAndEnvironmentBecomeColumnsRatherThanTags()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions
        {
            ApplicationName = "checkout",
            Environment = "staging",
        });

        using (var request = recorder.StartRequest(Info()))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 2_000, null));
        }

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal("checkout", record.Application);
        Assert.Equal("staging", record.Environment);

        // The values moved out of the tag bag, so a tag query cannot double-count them.
        Assert.True(record.Tags is null || !record.Tags.ContainsKey("app"));
    }

    [Fact]
    public async Task TenantAndUserAreStoredOnlyAsTruncatedHashes()
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { IdentificationSalt = "test-salt" });
        var client = new RunesvanerChatClient(new EchoClient(), recorder, provider: "openai");

        var options = new ChatOptions
        {
            ModelId = "gpt-5",
            AdditionalProperties = [],
        };
        options.AdditionalProperties![RunesvanerAttributionKeys.Tenant] = "acme-corp";
        options.AdditionalProperties![RunesvanerAttributionKeys.UserId] = "user-42";

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            options,
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));

        Assert.Equal(16, record.TenantHash?.Length);
        Assert.Equal(16, record.UserHash?.Length);
        Assert.Matches("^[0-9a-f]{16}$", record.TenantHash!);

        // Hashes are deterministic for a fixed salt, which is what makes per-tenant spend aggregable.
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes("test-salt\nacme-corp")))[..16],
            record.TenantHash);

        // The raw identifiers must not survive anywhere in the stored record.
        var json = JsonSerializer.Serialize(record, RunesvanerJsonContext.Default.RunesvanerRequestRecord);
        Assert.DoesNotContain("acme-corp", json, StringComparison.Ordinal);
        Assert.DoesNotContain("user-42", json, StringComparison.Ordinal);
        Assert.True(record.Tags is null || !record.Tags.ContainsKey(RunesvanerAttributionKeys.Tenant));
    }

    private static (InMemoryRunesvanerStore Store, RunesvanerRecorder Recorder) NewRecorder()
    {
        var store = new InMemoryRunesvanerStore();
        return (store, new RunesvanerRecorder(store, new RunesvanerOptions()));
    }

    private static ActivityListener EnableTracing()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };

        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static RunesvanerRequestInfo Info()
        => new(RunesvanerOperation.Chat, "test-provider", "gpt-5", null, new Dictionary<string, string>
        {
            ["feature"] = "chat",
        });

    private sealed class EchoClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = options?.ModelId,
                Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 },
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
