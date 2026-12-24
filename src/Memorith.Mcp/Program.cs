using Memorith.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// The Memorith MCP server (T4d.9): stdio transport, for a local MCP client such as Claude Desktop or Cursor, which starts
// it as a process. Settings: Memorith__BaseUrl and Memorith__ApiKey (a key with the scope insights:read) as environment
// variables, or --Memorith:BaseUrl / --Memorith:ApiKey arguments. stdout carries the protocol, so logs go to stderr.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddOptions<MemorithApiOptions>()
    .Bind(builder.Configuration.GetSection(MemorithApiOptions.SectionName))
    .Validate(o => o.Validate().Count == 0, "Memorith: set Memorith__BaseUrl (the API's URL) and Memorith__ApiKey (a key with the scope insights:read).")
    .ValidateOnStart();

builder.Services.AddHttpClient<MemorithInsightsClient>((sp, http) => MemorithInsightsClient.Configure(http, sp.GetRequiredService<IOptions<MemorithApiOptions>>()))
    .AddStandardResilienceHandler();

builder.Services.AddMcpServer(MemorithMcpServer.Configure)
    .WithStdioServerTransport()
    .WithTools<MemorySegmentTools>();

await builder.Build().RunAsync().ConfigureAwait(false);
