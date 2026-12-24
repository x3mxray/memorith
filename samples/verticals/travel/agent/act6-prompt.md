# Act 6 prompt: an agent for the marketer

The prompt the presenter pastes into Claude Desktop in act 6 of the Skywings demo ([script](../../../../docs/demo/travel-skywings.md#act-6-script)). Claude needs two connectors: **Memorith** (this repository's MCP server, `claude_desktop_config.example.json`) and **Sitecore Marketer MCP**.

## The prompt

> From Memorith's memory aggregates for the last 7 days, find the largest new visitor segment that our home page doesn't personalize for yet, and create a home-page hero variant for it in the Skywings brand voice.

## With the optional MarketingIQ insert

Append this sentence (the MarketingIQ connector must be on; its `ask` tool runs only when the prompt names MarketingIQ):

> Add the segment as an audience to the Skywings brand context, and ask MarketingIQ for the hero copy.

## What Claude is expected to do

1. `list_memory_segments(since: "7d")` (Memorith): a table of trait, value, count now and a week ago. A segment marked `isNew` was below the minimum group size a week ago; its previous count is not shown.
2. `get_perso_ver_by_page` (Marketer MCP) on the home page: the variants that exist (*Memory: family*, *Memory: couple*, *Affinity: beach*).
3. The largest new segment without a variant, for example `travelParty = friends`; `segment_trend(trait: "travelParty", value: "friends")` (Memorith) for its daily growth.
4. The hero copy from the Skywings brand kit (`get_brandkit_by_id`), or from MarketingIQ with the insert.
5. `search_assets`, `create_component_ds` (*Friends Getaway Banner*), `get_perso_cond_tmpls` (*Memorith memory trait*), `create_perso_version` (audience *Memory: friends*, condition `travelParty = friends`), `set_component_datasource` (Marketer MCP).

The presenter previews and publishes the variant in Page builder; the agent doesn't publish.

## If Claude goes off script

- It asks which segment: answer "the largest one marked new".
- It reads `travelParty` values the condition doesn't know: the condition compares exact values, and the travel pack's `travelParty` has only `solo`, `couple`, `family` and `friends`.
- Memorith answers that a trait is unknown: the error lists the traits the tenant segments by.
