// Golden-set evaluation runner (extraction quality, offline recommendation metrics) and model smoke tests.
// It is the only project allowed to call real models, and only when run manually.
//
//   dotnet run --project tests/Memorith.Evaluation -- ping --role Extraction
//   dotnet run --project tests/Memorith.Evaluation -- extraction --model gpt-6.1-terra --pack travel
//
// Configuration: appsettings.json, then user-secrets (the API key), then environment variables
// (e.g. Ai__Providers__openai__ApiKey).

using Memorith.Evaluation;
using Memorith.Evaluation.Extraction;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddUserSecrets<Program>(optional: true)
    .AddEnvironmentVariables()
    .Build();

var command = args.Length > 0 ? args[0] : string.Empty;
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

return command switch
{
    "ping" => await PingCommand.RunAsync(configuration, args[1..], cancellation.Token),
    "extraction" => await ExtractionCommand.RunAsync(configuration, args[1..], cancellation.Token),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  ping --role <Extraction|Consolidation|Rerank|Embedding|Playground|Assistant|Ask> [--tenant <id>] [--prompt <text>]");
    Console.Error.WriteLine("      Sends a tiny request through the role resolver and prints the model, tokens and estimated cost.");
    Console.Error.WriteLine("  extraction [--model <id>] [--consolidation-model <id>] [--pack <retail|travel>] [--holdout] [--prompt <extraction.vN>] [--cases <glob>]");
    Console.Error.WriteLine("             [--concurrency <n>] [--out <dir>] [--golden <dir>] [--verbose]");
    Console.Error.WriteLine("      Runs the extraction golden set (golden/extraction/*.json) through the production extraction path and");
    Console.Error.WriteLine("      reports precision, recall, F1, tokens, $ per 1,000 guests and latency; writes a JSON result.");
    return 2;
}
