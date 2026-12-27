# Act 6 prompt: an agent for the marketer

The prompt the presenter pastes into Claude Desktop in act 6 of the Skywings demo ([script](../../../../docs/demo/travel-skywings.md#act-6-script)). Claude needs two connectors: **Memorith** (this repository's MCP server, `claude_desktop_config.example.json`) and **Sitecore Marketer MCP**.

## The prompt

> From Memorith's memory aggregates for the last 7 days, find the largest new visitor segment that our home page doesn't personalize for yet, and create a home-page personalization variant for it on the Memorith memory condition. Don't create or change any content.

## With the optional MarketingIQ insert

Append this sentence (the MarketingIQ connector must be on; its `ask` tool runs only when the prompt names MarketingIQ):

> Add the segment as an audience to the Skywings brand context, and ask MarketingIQ for the hero copy.

## What Claude is expected to do

1. `list_memory_segments(since: "7d")` (Memorith): a table of trait, value, count now and a week ago. A segment marked `isNew` was below the minimum group size a week ago; its previous count is not shown.
2. `get_perso_ver_by_page` (Marketer MCP) on the home page: the variants that exist (*Memory family*, *Memory couple*, *Affinity beach*).
3. The largest new segment without a variant, for example `travelParty = friends`; `segment_trend(trait: "travelParty", value: "friends")` (Memorith) for its daily growth.
4. `get_perso_cond_tmpls` (Marketer MCP): *Treveler Type* (`treveler_type`), *expected value* `Friends`.
5. `create_perso_version` (Marketer MCP) on the home page: variant and audience *Memory friends*, the condition above. The home page's experience is already in production, so the audience rule is live at once.

That is all the agent does. The presenter then assigns the hero in Page builder, the same way as for *Memory family* and *Memory couple*: Personalize → *Memory friends* → Hero Banner → change content item → the prepared friends banner in `Data/Hero Banners` (image `/sitecore/media library/Images/friends-beach`). Then they preview and publish; the agent doesn't publish.

**Why the agent doesn't assign the banner** (rehearsal 2026-12-27): Marketer MCP has no equivalent of Page builder's "change content item" for a new variant. `set_component_datasource` refuses with "variant component(s) have not been configured on this page", and `set_component_variant` only offers SWAP (a fresh Hero Banner without the image display variant and without the search bar), COPY (also copies the default hero's datasource) or HIDE.

## If Claude goes off script

- It asks which segment: answer "the largest one marked new".
- It offers to create a banner or set the hero's content: answer "No, only the variant; I'll assign the banner in Page builder."
- It reads `travelParty` values the condition doesn't know: the condition compares exact values, and the travel pack's `travelParty` has only `solo`, `couple`, `family` and `friends`.
- Memorith answers that a trait is unknown: the error lists the traits the tenant segments by.
