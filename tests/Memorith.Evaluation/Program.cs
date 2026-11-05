// Golden-set evaluation runner (extraction quality, offline recommendation metrics) and model smoke tests.
// It is the only project allowed to call real models, and only when run manually.
//
//   dotnet run --project tests/Memorith.Evaluation -- ping --role Extraction
//
// Configuration: appsettings.json, then user-secrets (the API key), then environment variables
// (e.g. Ai__Providers__openai__ApiKey).

using Memorith.Evaluation;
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
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  ping --role <Extraction|Consolidation|Rerank|Embedding|Playground> [--tenant <id>] [--prompt <text>]");
    Console.Error.WriteLine("      Sends a tiny request through the role resolver and prints the model, tokens and estimated cost.");
    return 2;
}
