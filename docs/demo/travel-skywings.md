# Travel demo: Memorith on the SitecoreAI Skywings site

This is the source of truth for the demo: what it shows, how each act maps to Memorith features and plan tasks, how to install the site, and what has to change on it. The decision is recorded in [ADR-0016](../adr/0016-travel-demo-skywings.md). The original working notes (in Russian) are in [ai-memory-demo-context.md](../ai-memory-demo-context.md).

## Goal
A 12–15 minute talk segment showing that **AI memory** (facts the system learns from what visitors say) makes **SitecoreAI + Sitecore CDP + Sitecore Personalize** personalization better. CDP knows *what* a visitor did; memory knows *why*. The demo shows the two joined.

## The site: Skywings
Source: `https://github.com/Sitecore/sai-example-industry-verticals`. The checked commit is from 2026-03-13.

| | |
|---|---|
| App path | `industry-verticals/travel` |
| Site name | `skywings` |
| Stack | `@sitecore-content-sdk/nextjs` ^1.2.1, `@sitecore-cloudsdk/core` and `events` ^0.5.1, Next.js 15 (pages router), Tailwind / shadcn, `@sitecore-search/react` |
| Events | `src/Bootstrap.tsx` starts Cloud SDK (VIEW events) **only in production builds and only in normal mode**, so `npm run dev` sends nothing to CDP |
| Middleware | `src/middleware.ts`: Multisite + Redirects + PersonalizeMiddleware (off by default in dev) |
| Components | article-details / listing, deals, destination-details, destination-listing, hero-banner, promo, search-results, selected-articles, selected-destinations, subscribe and more |
| Destinations | `/sitecore/content/industry-verticals/skywings/home/Destinations`: Paris, Phuket, New York, Vancouver, Barcelona, Bali, Singapore, Tokyo, London |
| Blog | Includes Dubai, Abu Dhabi, Doha, Gulf Getaways, and several Bali articles |
| Serialization | `deployItems: Project.IndustryVerticals` (IAR: templates, renderings, tenant and site roots); SCS post-actions `Project.Travel-Content`, `Project.Travel-Media` (`authoring/items/industry-verticals/sites/skywings/*.module.json`) |

### Content model, as Memorith sees it
These are the catalog items for the travel pack. Each one is mapped through `Catalog:Kinds:{kind}` (architecture §7).

Checked against the serialized items in the Skywings repository (2026-11-25, upstream Release 4.1.1):
- Destinations are pages under `/home/Destinations/{Name}`.
- "Hotels" are **hotel options per destination**, not individual hotels: "Luxury Hotels", "Mid-Range Hotels", "Boutique Hotels", "Budget Options". They live under `/Data/Hotels/{Destination}/`, and the destination links them through its shared `Hotels` multilist (item IDs).
- Several fields are free text, which a fact rule can't match reliably:
  - `DirectFlights` = "Direct flights available from Singapore, Kuala Lumpur, Sydney, Tokyo";
  - `Price` = "from $799";
  - `TripPeriods` = "Mar-May, Sep-Nov";
  - `FlightTime` = "18-22 hours from US West Coast (with layovers)".

  T4d.2 therefore adds **structured** fields next to them and leaves the display text alone.

| Kind | Sitecore fields | Use in Memorith |
|---|---|---|
| `destination` | Title, ShortDescription, Content, Country, Continent, Label (for example Beach), Rating, NumberOfReviews, Temperatures, TripDuration, TripPeriods. Flight Info: Airports, Price, FlightTime, DirectFlights. Quick Facts: Visa, TimeZone, Currency, Language. Linked: Activities, Weather, TravelTips, Hotels, Highlights. **To add (T4d.2):** `DirectFromDXB` (checkbox), `FlightHoursFromDXB` (number), `PriceFromUsd` (number), `Seasons` (multi-value: spring, summer, autumn, winter), `FamilyFriendly`, `Romantic` (checkboxes) | Embedding text: title, descriptions, label, continent, activities. Categories: Label, Continent. Price: `PriceFromUsd` (the "from $799" text stays in attributes). Filterable: `directFromDXB`, `seasons`, `familyFriendly`, `romantic`, `continent`, `label` |
| `hotel` (hotel option of a destination) | Title, Description, PopularOptions, PriceRange (free text, local currency). **To add (T4d.2):** `FamilyFriendly`, `AdultsOnly`, `VegetarianFriendly`, `KidsClub` (checkboxes) | Related to its destination through the destination's `Hotels` field. The Edge source writes the destination's id into each hotel option as `destinationId` (T4d.3), which `ContextRelation` uses. Filterable: the four new flags |

## Demo scenario
Layout: the site on the left, the **Memory Inspector** on the right. The inspector is the Admin guest explorer's live mode: facts appear as they are learned, with category, source and time. The persona is **Anna, flying from Dubai (DXB)**.

| Act | What the audience sees | Memorith features | Tasks |
|---|---|---|---|
| 1. The site knows nothing | An anonymous visitor sees the standard hero and views Bali and the Maldives. The VIEW events reach CDP. "CDP knows *what*, not *why*" | Events forwarded by the head; behaviour aggregates on destination categories | T4.3, T4d.6 |
| 2. A talk with the consultant | In the chat: "This summer: me, my husband and two kids aged 5 and 8. My husband is vegetarian. We were in Bali last year. We can't manage layovers over 2 hours." The inspector shows the new facts: travel party family 2+2, partner diet vegetarian, visited Bali 2025, max layover 2 h, season summer | Assistant endpoint; CHAT signals; `extraction.v3` + travel pack; `about = companion` | T4d.5, T3c.2, T4d.7 |
| 3. The site rearranges itself | The site shows a family destination with a direct flight from DXB. Bali is gone. Hotels with a kids club and a vegetarian menu come first, and a "Why we suggest this" block explains why. Then the CDP guest profile with its `memory_*` data-extension keys, and a Page builder variant chosen by the audience `memory_travelParty = family` | Fact rules; item kinds; destination → hotel context; explanations; CDP Sync | T3c.4, T3c.5, T4.2, T4d.8 |
| 4. Life changes (the main "wow") | "The kids are staying with grandma; it's just the two of us for our anniversary." The fact is **superseded**, and the site switches to romantic, adults-only options | Write cycle UPDATE (`is` is single-valued); occasion intent with an expiry; profile hash → new cache key | T3c.5, T4d.4 |
| 5. Another device, and "forget this" | Anna logs in on a phone; IDENTITY merges the profiles and her memory is there. "Forget that my husband is vegetarian" removes the fact from memory and from CDP | Identity merge; `retracts` → DELETE; trait removal in CDP | T4.5, T4.2, T4d.6 |
| 6. An agent for the marketer | Claude (or Cursor) with Sitecore Marketer MCP (`https://marketer.sitecorecloud.io/mcp/marketer-mcp-prod`) and the Memorith MCP server, asked: "From the memory aggregates, create a home-page personalization for the largest new segment." A hero variant appears in Page builder | Insights endpoint (aggregates only, minimum group size); Memorith MCP | T4d.9 |

- **Bonus:** split screen, with two memories, one page and two different sites.
- **Safety net:**
  - a reset script that clears the memory and the CDP guest;
  - a pre-recorded video of every act;
  - deleting the agent-created variant after the demo (T4d.10).

### Timing budget
These are the targets to rehearse against:
- a chat turn reaches the inspector within **10 s**;
- the next page view reflects the new facts.

The demo tenant therefore runs with:
- `Extraction:Mode = Eager`, so an anonymous visitor is extracted at once rather than parked until they return;
- `Ingestion:Batch:MaxSignals = 1`, so every chat turn closes its batch;
- the batch timer at its default.

The new facts change the profile hash, so the next recommendation read misses the cache and computes inline (no LLM).

## Integration points
1. **Next.js middleware / server route.** It reads facts and recommendations from Memorith for the Cloud SDK guest (server-side, with the API key) and passes them to server components. It also forwards Cloud SDK events with the item id. This is the integration kit from T4.3; the Skywings wiring is T4d.6.
2. **CDP guest data extensions** (`/v2.1/guests/{guestRef}/extensions/...`). The CDP Sync Worker writes `memory_*` keys, which can be used in audience conditions and decision models (T4.1, T4.2).
3. **Personalize decision model → Data Systems connection.** Personalize calls Memorith itself. **Limit:** `${guest.*}` cannot be used in the connection's URL, headers or body, so passing the guest must be verified (T4.4). Until then, point 2 drives audiences.
4. **Triggered experience / webhook.** An event (for example `ORDER_CHECKOUT`) asks Memorith to refresh the guest (`POST /v1/webhooks/personalize`).

CDP events involved:
- VIEW (automatic);
- IDENTITY;
- ADD, CONFIRM, CHECKOUT / ORDER_CHECKOUT, mapped by the travel pack's event aliases;
- the optional custom event `MEMORY_FACT_LEARNED`, sent by the CDP Sync Worker.

**Positioning:** CDP stores behavioural events and attributes; memory stores meaning from conversation; the demo shows them joined.

## Installation runbook
T4d.1 follows these steps and records the real values here, but no secrets: they go to user-secrets or the hosting secret store.

0. **Prerequisites.**
   - A separate **non-production** environment, for example `ai-memory-demo`;
   - Admin rights in the Sitecore Cloud Portal;
   - a GitHub account;
   - Node 22.
1. **Repository.**
   - Use the template ("Use this template") to create your own repository.
   - In `xmcloud.build.json`, set `enabled: false` for `nextjsstarter`, `luxury-retail`, `healthcare` and `energy`, and keep `travel`.
   - Replace `jssDeploymentSecret` with your own.
   - Leave `postActions.scsModules` unchanged the first time.
2. **Deploy.**
   - Cloud Portal → Deploy → Create environment → GitHub repo / branch → Build and deploy (about 20–40 min).
   - Check the deploy items and SCS post-actions in the log.
   - If split deployment is on, add the `travel` editing host by hand.
3. **SitecoreAI.**
   - Check `/sitecore/content/industry-verticals/skywings`, and open the Skywings site in Page builder.
   - **Assign the Analytics identifier** (Sites → Skywings → Settings → Analytics and personalization). The site came in through serialization and may not get one automatically.
   - **Publish** the whole site to Experience Edge.
4. **Local run.**
   - Run `cd industry-verticals/travel && cp .env.remote.example .env.local && npm install && npm run dev`.
   - Set these variables from Deploy → Developer settings:
     - `SITECORE_EDGE_CONTEXT_ID`
     - `NEXT_PUBLIC_SITECORE_EDGE_CONTEXT_ID`
     - `SITECORE_EDITING_SECRET`
     - `NEXT_PUBLIC_DEFAULT_SITE_NAME=skywings`
     - `NEXT_PUBLIC_DEFAULT_LANGUAGE=en`
   - To check CDP and personalization, use `npm run build && npm run next:start`.
5. **Vercel.**
   - Root Directory `industry-verticals/travel`, Node 22.
   - Variables:
     - the Live context ID;
     - `NEXT_PUBLIC_BASE_URL`;
     - `NEXT_PUBLIC_PERSONALIZE_SCOPE`, if `PAGES_PERSONALIZE_SCOPE` is set;
     - `PERSONALIZE_MIDDLEWARE_CDP_TIMEOUT=1000`;
     - `PERSONALIZE_MIDDLEWARE_EDGE_TIMEOUT=1000`.
   - Set the site's hostname in SitecoreAI.
6. **Sitecore Search.** Skip it: the source in the README (1197636) belongs to a Sitecore account. Don't open `/search` in the demo.
7. **Smoke test.**
   - The Cloud SDK cookie is set, and requests go to `edge-platform.sitecorecloud.io`.
   - A guest with a VIEW appears in CDP → Guests.
   - A test hero variant made in Page builder is visible on Vercel.
8. **Memorith side** (after the smoke test):
   - record the CDP client key, point of sale and API credentials as secrets (resolves blocker B4);
   - create the `travel` tenant and its API keys (`create-api-key`);
   - point `Catalog:Source = edge` at the environment (T4d.3): start from `samples/verticals/travel/catalog.edge.settings.json`, fill in the ids of the `Destinations` item, the `Data/Hotels` item and the two templates, and set the Delivery API key (`Catalog:Edge:ApiKey`) or the live context ID (`Catalog:Edge:ContextId`) as a secret, never in the file;
   - run `sync-catalog --tenant travel`, and check that every destination and hotel option is imported and each hotel option has its `destinationId`;
   - record a few Edge responses (no secrets) and replace the synthetic ones in `tests/Memorith.Connectors.Sitecore.ExperienceEdge.Tests/Responses/`;
   - load `samples/verticals/travel/appsettings.travel.json` (T4d.4).

## Content changes on Skywings (T4d.2, in the Skywings repository)
- **Destination text:** rewrite `FlightTime` and `DirectFlights` for departures from **DXB**. They are display text.
- **Destination template:** add the structured fields `DirectFromDXB`, `FlightHoursFromDXB`, `PriceFromUsd`, `Seasons`, `FamilyFriendly` and `Romantic`, and fill them in for every destination.
- **Hotel template:** add the checkboxes `FamilyFriendly`, `AdultsOnly`, `VegetarianFriendly` and `KidsClub`.
- **Hotel options for the acts:** each demo destination needs options that make the acts clear, for example a "Family resorts" option (kids club, vegetarian menu) and an "Adults-only retreats" option. Add them under `/Data/Hotels/{Destination}/` and link them in the destination's `Hotels` field.
- **Destinations:** grow to 8–10, including the **Maldives** (new destination page, hotel options, media).
- **Deploy:** serialize the template and content changes (`Project.IndustryVerticals` for templates, `Project.Travel-Content` / `Project.Travel-Media` for content), deploy, and publish to Experience Edge.

## Site changes on Skywings (T4d.6, in the Skywings repository)
- The consultant chat widget, which goes through the head's server route to `POST /v1/assistant/{guestRef}/turns`.
- The destination listing and the home "selected destinations", ranked by `GET /v1/recommendations` (slot `home-destinations`); hotels on a destination page (slot `destination-hotels`, `context` = destination id).
- The "Why we suggest this" block, rendered from the explanation `key` / `text`.
- VIEW events forwarded with the item id.
- A demo login (email only) that sends IDENTITY to Cloud SDK and to Memorith.
