using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Memorith.Mcp;

/// <summary>The server's name and instructions, shared by the stdio host and the tests.</summary>
public static class MemorithMcpServer
{
    public const string Name = "memorith";

    public const string Instructions =
        "Memorith is a visitor-memory service. These tools show what its memory has learned about visitors as a whole: counts " +
        "of visitors per trait value (segments) and how they changed. They never return a visitor, a fact or a group smaller " +
        "than the minimum group size. Use list_memory_segments first to see the traits and segments, then segment_trend for " +
        "the growth of one segment.";

    public static void Configure(McpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ServerInfo = new Implementation { Name = Name, Version = "1.0.0" };
        options.ServerInstructions = Instructions;
    }
}
