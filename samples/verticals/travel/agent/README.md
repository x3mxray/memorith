# Agent samples (act 6)

What act 6 of the Skywings demo needs on the agent side ([script](../../../../docs/demo/travel-skywings.md#act-6-script)): the prompt, and the Memorith MCP server as a Claude Desktop connector.

| File | What it is |
|---|---|
| `act6-prompt.md` | The prompt, the optional MarketingIQ sentence, and the tool calls Claude is expected to make. |
| `claude_desktop_config.example.json` | The `memorith` entry for Claude Desktop's `claude_desktop_config.json`. |

## The Memorith MCP server

`src/Memorith.Mcp` (executable `memorith-mcp`) is a stdio MCP server over the Insights API (T4d.9). Its tools:

- `list_memory_segments(since?, trait?)`: visitors per trait value now and at the start of the period, largest first.
- `segment_trend(trait, value, since?)`: one segment's size at the start of the period, each day after it, and now.

Both see only aggregates. The API never returns a group smaller than `Insights:MinGroupSize` (default 20), a visitor id or a fact.

### Connect it to Claude Desktop

1. Create a key that can only read insights, on the machine that runs the demo host's database:

   ```bash
   dotnet run --project src/Memorith.Workers -- create-api-key --tenant travel --name marketer-mcp --scope insights:read
   ```

2. Open Claude Desktop → Settings → Developer → Edit Config, and add the `memorith` entry from `claude_desktop_config.example.json`. Set:
   - the path to `src/Memorith.Mcp` in your checkout;
   - `Memorith__BaseUrl`: the demo host (the ngrok URL) or `http://localhost:<api port>` for a local stack;
   - `Memorith__ApiKey`: the key from step 1.

   `dotnet run` builds the server on first start, which can take longer than Claude Desktop waits. Build it once first (`dotnet build src/Memorith.Mcp`), or publish it (`dotnet publish src/Memorith.Mcp -c Release -o <folder>`) and set `"command"` to `<folder>/memorith-mcp.exe` with no `args`.

3. Restart Claude Desktop. The Memorith connector lists the two tools. Ask "Which memory segments grew this week?" to check it.

The key stays in the Claude Desktop config on the presenter's machine; it can read nothing but aggregates.

### Data for the demo

Synthetic (persona) guests never count, and a segment shows only once it reaches the minimum group size. For act 6 the `friends` segment has to grow during the rehearsal week from real sessions, or the demo tenant needs a lower minimum, for example in the demo host's settings or user-secrets:

```json
{ "Insights": { "Tenants": { "<travel tenant id>": { "MinGroupSize": 3 } } } }
```

`Insights:MinGroupSize` is never below 2. Memory older than the Insights recorder is counted after `dotnet run --project src/Memorith.Workers -- backfill-insights --tenant travel`.
