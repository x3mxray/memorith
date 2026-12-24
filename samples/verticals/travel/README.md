# Travel tenant (the Skywings demo)

Settings and fixtures for a Memorith tenant on the `travel` vertical pack. The demo itself is described in [docs/demo/travel-skywings.md](../../../docs/demo/travel-skywings.md).

| File | What it is |
|---|---|
| `appsettings.travel.json` | The tenant's settings: pack, catalog, slots, extraction pace and CDP sink. Loaded as a settings file (below). |
| `catalog.edge.settings.json` | Switches the catalog to Sitecore Experience Edge (T4d.3). Load it **after** `appsettings.travel.json`. Its item and template ids are the Skywings demo environment's (another environment has its own); hotel options are read only when a destination links them (`LinkedOnly`). |
| `appsettings.demo-host.json` | Turns on the Workers' scheduled catalog sync and the CDP sync for the demo host (a local stack behind ngrok, [demo runbook step 9](../../../docs/demo/travel-skywings.md#installation-runbook)). Load it last. The CDP sync also needs `Cdp:Events:ContextId` in user-secrets (below). |
| `personas/anna-dxb.json` | The demo persona: Anna's chat turns for acts 2, 4 and 5, with the facts each turn should produce, plus her login email and the phone (second browser id) of act 5. |
| `sitecore/` | The SitecoreAI custom condition and the headless personalization that read the `memory*` traits (T4.2, T4d.8). |
| `agent/` | Act 6: the prompt for Claude with Sitecore Marketer MCP, and the Memorith MCP server as a Claude Desktop connector (T4d.9). |

## Loading the settings

The services read extra JSON files listed in `MEMORITH_SETTINGS` (separated by `;`). These files override the service's `appsettings*.json`. User-secrets, environment variables and the command line override them in turn.

Locally, the AppHost sets the variable for Api, Workers and Admin from `--Settings`. Paths are relative to the repository root:

```bash
# On the synthetic fixture (samples/catalog/travel)
dotnet run --project src/Memorith.AppHost -- --Settings samples/verticals/travel/appsettings.travel.json

# On Skywings' Experience Edge content
dotnet run --project src/Memorith.AppHost -- --Settings "samples/verticals/travel/appsettings.travel.json;samples/verticals/travel/catalog.edge.settings.json"
```

In a container, mount the files and set `MEMORITH_SETTINGS` to their paths.

## What `appsettings.travel.json` sets

- **Pack:** `Vertical:Pack = travel`. The pack holds the fact rules, the explanation texts and the CDP trait map, so they aren't repeated here. To change one for this deployment, override it under `Vertical:Packs:travel`. For example, `Vertical:Packs:travel:Explanations:reason.family` changes the "Great for families with kids" text.
- **Catalog:** destinations and hotel options are item kinds, each with its own field map, embedding fields and filterable attributes. Each kind sets its own `Ignore` list, which replaces the global one (the Workers' defaults carry the retail sample's list). It also drops the Sitecore system fields the Edge source reads (`__Created`, `__Updated`, `__Sortorder`), so an edit that changes only them doesn't count as a content change. The JSON feed is the synthetic fixture. Products that leave the feed are deactivated (`MissingProducts = Deactivate`).
- **Slots:**
  - `home-destinations`: destinations.
  - `destination-hotels`: the hotel options of the destination given as `context` (`ContextRelation = destinationId`).
  - `deals`: hotel options from every destination. Skywings' Deals component still renders its own CMS items; the slot is ready for when it lists catalog items.

  Co-purchase weighs 0 everywhere: travellers don't buy baskets. Fact rules weigh 1.0, not the default 0.30, so what the visitor told us outranks what they browsed. The demo's act 1 views of Bali and the Maldives (both `Beach`) give a `Beach` affinity and pull the profile embedding towards beaches. With the default weight, that put the Maldives (summer, but not family friendly) above Barcelona (summer and family friendly) in act 3. Now one matching rule (0.3) is worth more than the whole affinity factor (at most 0.25). The fixture and the Edge map have no stock field (`InStock = null`), so no item is dropped as out of stock. All three slots are warmed up when a session starts.
- **Ask** (`POST /v1/ask`, T4d.11): which fields of each kind the Ask model sees when it answers a visitor's question from the catalog. Fields the fixture lacks (`flightTime`, `highlights`, `visa`, ...) come from the Edge catalog and are skipped where missing. A hotel option has `Parent = destinationId`: the prompt shows which destination it belongs to, and a citation names that destination and links to its page, since hotel options have no page of their own.
- **Identity providers** ([ADR-0019](../../../docs/adr/0019-identity-providers-are-configuration.md)): `email` (stored only as its SHA-256) and `membershipId`, the providers of Skywings' SitecoreAI identity rules. The demo login sends them on an IDENTITY event as `identifiers: [{ "provider": "email", "id": ... }, { "provider": "membershipId", "id": ... }]`. A login on a second device shares one of them, which merges the two guests. Either can also be a `guestRefKind` on reads. Add or remove providers here; the code knows none of them.
- **Pace:** `Extraction:Mode = Eager` and `Ingestion:Batch:MaxSignals = 1`. Every chat turn is extracted at once, so a new fact reaches the Memory Inspector and the next page view within about 10 s.
- **CDP:** the `event` sink with `Cdp:Events:SiteId = skywings`. It writes the `MEMORITH_TRAITS` events that the Page builder condition in `sitecore/` reads (ADR-0018). The sync stays off until it has somewhere to write. Turn it on together with the site's Live context ID, which is a secret:

  ```bash
  dotnet user-secrets set "Cdp:Events:ContextId" <Live context id> --project src/Memorith.AppHost
  dotnet user-secrets set "Cdp:Sync:Enabled" true --project src/Memorith.AppHost
  ```

## The scenario test

`TravelScenarioTests` (in `tests/Memorith.IntegrationTests/Scenarios`) runs the real API and a Workers-like host with this file. It first sends act 1's beach views through `POST /v1/events`, then plays Anna's turns through `POST /v1/assistant/{guestRef}/turns`, using fake models and a recording CDP sink. Before act 5 she logs in on the laptop (an IDENTITY event with her email), then views a destination on her phone and logs in there too: the phone's visitor merges into the laptop's, and act 5's "forget this" is typed on the phone. After each act it checks:

- the stored facts;
- the recommendations and their "Why we suggest this" text;
- the `memory*` traits sent to CDP.

```bash
dotnet test --project tests/Memorith.IntegrationTests --filter-class "*TravelScenarioTests"
```

The same test runs a retail persona (`samples/verticals/retail/`) with the retail settings file, which shows the infrastructure has no travel-specific code.
