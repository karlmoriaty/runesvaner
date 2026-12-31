using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Runesvaner;
using Runesvaner.MicrosoftExtensionsAI;
using Runesvaner.Storage.Jsonl;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Covers the capture-time safeguards docs/09-security-privacy.md requires: a redactor must run before content
/// is stored (§12), keys and cookies must never be written (§3.4), and stored hashes must not be recoverable
/// by dictionary (§3.2).
/// </summary>
public sealed class ContentRedactionTests
{
    private const string PromptWithSecrets =
        "Please use api-key=sk-proj-abcdefghijklmnopqrstuvwxyz123456 and " +
        "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefghijklmnopqrstuvwxyz123456 " +
        "plus AWS AKIAABCDEFGHIJKLMNOP for the demo.";

    [Fact]
    public async Task Full_ScrubsSecretsButKeepsLengthsAndDiagnosis()
    {
        var content = await CaptureAsync(PromptWithSecrets, "ok", new RunesvanerContentPolicy
        {
            Mode = ContentCaptureMode.Full,
        });

        Assert.NotNull(content.Prompt);
        Assert.DoesNotContain("sk-proj-abcdefghijklmnopqrstuvwxyz123456", content.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", content.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAABCDEFGHIJKLMNOP", content.Prompt, StringComparison.Ordinal);

        // Ordinary prose survives: a redactor that mangles text destroys the reason Full mode exists.
        Assert.Contains("Please use", content.Prompt, StringComparison.Ordinal);
        Assert.Contains("for the demo", content.Prompt, StringComparison.Ordinal);

        // The length still describes the bytes as sent, which is what token accounting compares against.
        Assert.Equal(PromptWithSecrets.Length, content.PromptLength);
        Assert.Equal("secrets-v1", content.RedactorVersion);
    }

    [Fact]
    public async Task Metadata_NeverStoresTextButStillHashes()
    {
        var content = await CaptureAsync(PromptWithSecrets, "ok", new RunesvanerContentPolicy
        {
            Mode = ContentCaptureMode.Metadata,
        });

        Assert.Null(content.Prompt);
        Assert.Null(content.Response);
        Assert.NotNull(content.PromptHash);
        Assert.Null(content.RedactorVersion);
    }

    [Fact]
    public async Task Bound_CutsStoredTextAndMarksTruncation()
    {
        var longPrompt = new string('x', 4_000);

        var content = await CaptureAsync(longPrompt, "ok", new RunesvanerContentPolicy
        {
            Mode = ContentCaptureMode.Full,
            MaxCharacters = 100,
        });

        Assert.Equal(100, content.Prompt?.Length);
        Assert.True(content.PromptTruncated);
        Assert.False(content.ResponseTruncated);

        // The full length is still recorded, so a truncated capture is visible instead of looking like a
        // shorter prompt.
        Assert.Equal(4_000, content.PromptLength);
    }

    [Fact]
    public void ContentHashIsKeyedAndStableWithinASalt()
    {
        var first = RunesvanerContentCaptureFactory.Hash("prompt", "salt-one");
        var same = RunesvanerContentCaptureFactory.Hash("prompt", "salt-one");
        var otherSalt = RunesvanerContentCaptureFactory.Hash("prompt", "salt-two");
        var unsaltedSha = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("prompt")))[..16];

        Assert.Equal(first, same);
        Assert.NotEqual(first, otherSalt);

        // An unsalted digest of a short prompt is recoverable by dictionary, which would leak the prompt
        // through the very mode whose purpose is not to store it.
        Assert.NotEqual(unsaltedSha, first);
        Assert.Matches("^[0-9a-f]{16}$", first);
    }

    [Fact]
    public async Task Redactor_IsReplaceable()
    {
        var content = await CaptureAsync("keep 42 but hide this", "ok", new RunesvanerContentPolicy
        {
            Mode = ContentCaptureMode.Full,
            Redactor = new UpperCaseRedactor(),
        });

        Assert.Equal("KEEP 42 BUT HIDE THIS", content.Prompt);
        Assert.Equal("test-upper", content.RedactorVersion);
    }

    [Fact]
    public async Task Studio_SurfacesRedactionAndTruncation()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), "runesvaner-studio-redaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);

        try
        {
            var store = new JsonlRunesvanerStore(dataPath);
            await store.WriteAsync(
                Record(RunesvanerContentCaptureFactory.Create(
                    PromptWithSecrets,
                    "ok",
                    ContentCaptureMode.Full,
                    RunesvanerSecretRedactor.Shared,
                    20,
                    "salt")),
                TestContext.Current.CancellationToken);

            using var factory = new StudioFactory(dataPath);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");

            var detail = await client.GetStringAsync("/api/requests/studio-1", TestContext.Current.CancellationToken);

            Assert.Contains("redactorVersion", detail, StringComparison.Ordinal);
            Assert.Contains("promptTruncated", detail, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-proj-abcdefghijklmnopqrstuvwxyz123456", detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private static async Task<RunesvanerContentCapture> CaptureAsync(
        string prompt,
        string response,
        RunesvanerContentPolicy policy)
    {
        var store = new InMemoryRunesvanerStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions());
        var client = new RunesvanerChatClient(new StaticChatClient(response), recorder, content: policy);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, prompt)],
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ReadRequestsAsync(null, 10, TestContext.Current.CancellationToken));
        Assert.NotNull(record.Content);
        return record.Content!;
    }

    private static RunesvanerRequestRecord Record(RunesvanerContentCapture? content) => new(
        "runesvaner.request.v1",
        "studio-1",
        "Chat",
        "openai",
        "gpt-5",
        "gpt-5",
        DateTimeOffset.UtcNow,
        1_000,
        500,
        "Ok",
        new RunesvanerUsage(10, 5, null, null, UsageSource.Provider),
        [],
        null,
        null,
        null,
        "studio-session",
        content);

    private sealed class StudioFactory : WebApplicationFactory<Program>
    {
        private readonly string _dataPath;

        public StudioFactory(string dataPath) => _dataPath = dataPath;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Studio:Token", "test-token");
            builder.UseSetting("Studio:DataPath", _dataPath);
        }
    }

    private sealed class UpperCaseRedactor : IRunesvanerContentRedactor
    {
        public string Version => "test-upper";

        public string Redact(string text) => text.ToUpperInvariant();
    }

    private sealed class StaticChatClient : IChatClient
    {
        private readonly string _response;

        public StaticChatClient(string response) => _response = response;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _response))
            {
                ModelId = options?.ModelId,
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
