using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using Microsoft.Extensions.AI;
using OpenAI;
using Runesvaner;
using Runesvaner.Http;
using Runesvaner.MicrosoftExtensionsAI;
using Runesvaner.Storage.Jsonl;

// Real-provider sample: one request against an OpenAI-compatible endpoint (OpenAI, DeepSeek, Qwen, Kimi,
// a gateway, ...). Nothing is sent unless RUNESVANER_API_KEY and RUNESVANER_MODEL are set.
//
// Required:
//   RUNESVANER_API_KEY       provider API key
//   RUNESVANER_MODEL         model identifier the endpoint expects
// Optional:
//   RUNESVANER_BASE_URL      OpenAI-compatible base URL (default https://api.openai.com/v1/)
//   RUNESVANER_PROVIDER      provider name used for price lookup (default openai)
//   RUNESVANER_PRICE_TABLE   path to a JSON price table replacing the built-in snapshot
//   RUNESVANER_DATA_PATH     capture directory (default .runesvaner)
var apiKey = Environment.GetEnvironmentVariable("RUNESVANER_API_KEY");
var model = Environment.GetEnvironmentVariable("RUNESVANER_MODEL");

if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
{
    Console.Error.WriteLine("Set RUNESVANER_API_KEY and RUNESVANER_MODEL to make one real request.");
    Console.Error.WriteLine("Optional: RUNESVANER_BASE_URL (OpenAI-compatible base URL),");
    Console.Error.WriteLine("          RUNESVANER_PROVIDER (price-table provider, default openai),");
    Console.Error.WriteLine("          RUNESVANER_PRICE_TABLE (JSON price table), RUNESVANER_DATA_PATH (default .runesvaner).");
    return 2;
}

var baseUrl = Environment.GetEnvironmentVariable("RUNESVANER_BASE_URL");
if (string.IsNullOrWhiteSpace(baseUrl))
{
    baseUrl = "https://api.openai.com/v1/";
}

if (!baseUrl.EndsWith('/'))
{
    baseUrl += "/";
}

var provider = Environment.GetEnvironmentVariable("RUNESVANER_PROVIDER");
if (string.IsNullOrWhiteSpace(provider))
{
    provider = "openai";
}

var dataPath = Environment.GetEnvironmentVariable("RUNESVANER_DATA_PATH");
if (string.IsNullOrWhiteSpace(dataPath))
{
    dataPath = ".runesvaner";
}

var options = new RunesvanerOptions
{
    ApplicationName = "sample-real-provider",
    Provider = provider,
    Endpoint = baseUrl,
    StorageMode = StorageMode.Jsonl,
    StoragePath = dataPath,
};

var priceTablePath = Environment.GetEnvironmentVariable("RUNESVANER_PRICE_TABLE");
if (!string.IsNullOrWhiteSpace(priceTablePath))
{
    options.PricingTable = RunesvanerPriceTableLoader.Load(priceTablePath);
}

var store = new JsonlRunesvanerStore(dataPath);
var queries = new JsonlRunesvanerQueryStore(dataPath);
var recorder = new RunesvanerRecorder(store, options);

using var httpClient = new HttpClient(
    new RunesvanerHttpHandler(RunesvanerHttpHandler.CreateSocketsHandler()));
var openAi = new OpenAI.Chat.ChatClient(
    model,
    new ApiKeyCredential(apiKey),
    new OpenAIClientOptions
    {
        Endpoint = new Uri(baseUrl),
        Transport = new HttpClientPipelineTransport(httpClient),
    });
var client = new RunesvanerChatClient(openAi.AsIChatClient(), recorder);

Console.WriteLine($"provider={provider} model={model} endpoint={baseUrl}");

var response = await client.GetResponseAsync(
    [new ChatMessage(ChatRole.User, "In one sentence, what does an AI request profiler measure?")]);

Console.WriteLine(response.Text);

await recorder.FlushAsync();

var record = (await queries.ReadRequestsAsync(null, 1))[0];

Console.WriteLine();
Console.WriteLine($"status:   {record.Status}");
Console.WriteLine($"duration: {record.DurationUs / 1000.0:F1} ms  ({record.Segments.Length} segments)");
Console.WriteLine(
    $"usage:    input={Format(record.Usage?.InputTokens)} output={Format(record.Usage?.OutputTokens)} "
    + $"source={record.Usage?.Source.ToString() ?? "-"}");
Console.WriteLine($"cost:     {FormatCost(record.Cost)}");

if (record.Cost?.Status != CostStatus.Known)
{
    Console.WriteLine();
    Console.WriteLine("Cost is unknown because the built-in price snapshot has no entry for this provider/model.");
    Console.WriteLine("Set RUNESVANER_PRICE_TABLE=<file.json> (see pricing/README.md) or choose RUNESVANER_PROVIDER and");
    Console.WriteLine("RUNESVANER_MODEL that match a built-in entry (anthropic or azure-openai).");
}

Console.WriteLine();
Console.WriteLine($"Captured to {Path.GetFullPath(dataPath)}");
Console.WriteLine($"next: dotnet run --project src/Runesvaner.Cli -c Release -- report --path \"{dataPath}\"");

return 0;

static string Format(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

static string FormatCost(CostBreakdown? cost)
    => cost is null
        ? "-"
        : cost.Status == CostStatus.Known && cost.Total is { } total
            ? $"{total.ToString("F6", CultureInfo.InvariantCulture)} {cost.Currency} "
              + $"({cost.Status}, price table {cost.PriceTableVersion})"
            : $"{cost.Status} (price table {cost.PriceTableVersion})";
