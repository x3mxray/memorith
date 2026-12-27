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
| Stack | `@sitecore-content-sdk/nextjs` ^1.2.1, `@sitecore-cloudsdk/core` and `events` ^0.5.1, Next.js 15 (pages router), Tailwind / shadcn. Search: the Content SDK's own hooks (`@sitecore-content-sdk/nextjs/search`) |
| Events | `src/Bootstrap.tsx` starts Cloud SDK (VIEW events) **only in production builds and only in normal mode**, so `npm run dev` sends nothing to CDP |
| Search | Since 2026-12-03 the demo's copy uses the **search embedded in SitecoreAI** instead of upstream's standalone Sitecore Search. `useSearch` / `useInfiniteSearch` query Edge `/v1/search` from the browser with the client Edge context ID; the only setting is `NEXT_PUBLIC_SEARCH_INDEX_ID`. They drive the header preview, `/search` and the destination listing. On Content SDK 1.x the API takes only keyphrase, sort and paging (no facets or suggestions). Search is **optional**: without the index ID (`isSearchEnabled`, `src/constants/search.ts`) the search button is hidden and the listing and `/search` show a placeholder. The destination listing gets its cards **only** from search, in search order, until T4d.6 adds Memorith's ordering |
| Middleware | `src/middleware.ts`: Multisite + Redirects + PersonalizeMiddleware (off by default in dev) |
| Components | article-details / listing, deals, destination-details, destination-listing, hero-banner, promo, search-results, selected-articles, selected-destinations, subscribe and more |
| Destinations | `/sitecore/content/industry-verticals/skywings/home/Destinations`: Paris, Phuket, New York, Vancouver, Barcelona, Bali, Singapore, Tokyo, London, and the Maldives (added by T4d.2) |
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

## The demo environment
Installed by T4d.1 on 2026-12-03. Secrets and ids (context IDs, the editing secret) are kept in Vercel, the Skywings repository's deployment settings and Memorith's user-secrets, never here. The organization and CM host are recorded in the Skywings repository's `docs/memorith/tasks.md`.

| | |
|---|---|
| SitecoreAI | A non-production (staging) environment, deployed from `main` of the private Skywings repository. All five template sites are installed (the template's default); split deployment with one editing host, `travel`. Analytics identifier `skywings` |
| Head | **https://sitecore-memory-demo-nine.vercel.app** on Vercel: root `industry-verticals/travel`, Node 22, built from `main` with the Experience Edge **Live** context |
| Memorith | **https://gwenda-includible-untidily.ngrok-free.dev**: the presenter's local AppHost behind ngrok, on the ngrok account's static free domain (runbook step 9). It answers only while that laptop runs the stack and the tunnel |
| Vercel variables | `SITECORE_EDGE_CONTEXT_ID` and `NEXT_PUBLIC_SITECORE_EDGE_CONTEXT_ID` (both the Live context ID), `NEXT_PUBLIC_DEFAULT_SITE_NAME=skywings`, `NEXT_PUBLIC_DEFAULT_LANGUAGE=en`, `NEXT_PUBLIC_BASE_URL` (Production only), `PERSONALIZE_MIDDLEWARE_CDP_TIMEOUT=2000`, `PERSONALIZE_MIDDLEWARE_EDGE_TIMEOUT=2000`, `NEXT_PUBLIC_SEARCH_INDEX_ID` (the search source ID below). No editing secret, no `NEXT_PUBLIC_PERSONALIZE_SCOPE` |
| CDP and personalization | **Embedded in SitecoreAI only**: Page builder personalization and the site's analytics. The organization has **no standalone Sitecore CDP or Sitecore Personalize app** |
| Search | **SitecoreAI search** (embedded), set up 2026-12-03: a content source "Fly Destinations" on the DestinationPage template (its search source ID is in Vercel as `NEXT_PUBLIC_SEARCH_INDEX_ID`), fuzzy search on. It returned the 9 upstream destinations, and the Maldives since T4d.2. Upstream's standalone Sitecore Search (source 1197636, a Sitecore account) is not used |

### What the embedded CDP and personalization mean for Memorith
Events need no CDP credentials: Cloud SDK posts them to the Edge proxy (`edge-platform.sitecorecloud.io/v1/events?sitecoreContextId=…&siteId=skywings`), which looks up the CDP tenant and point of sale itself, so `pos` and `client_key` are empty in the payload (the response carries the tenant's client key). The proxy also accepts events sent from a server with only `browser_id` in the body: a custom `MEMORY_TRAITS` event for a test browser returned 201 on 2026-12-03.

**The embedded CDP has no Guest REST API** (found 2026-12-04). The client key and API token found on 2026-12-03 ("CDP QA") belong to the organization's former standalone CDP licence: they authenticate, but that store's newest guest is from 2026-10-07 and the site's visitors answer 404 there. The embedded CDP is written through **events** and **Profile import** (profile extensions, identified profiles only). It is read back through a **headless personalization** (found 2026-12-09; before that, only the Profiles UI showed a profile: architecture risks #23 and #25). The personalization's API response template is server-side JavaScript over `profile`, and Edge's `POST /v1/personalize/v2/callFlows?siteId=skywings` runs it for a browser id with only the context id. Skywings' `visitor_inspector` returns the whole profile (sessions, events, contact, identifiers, affinities) to the SE Inspect panel (the Skywings repository's task S5). So:

| Integration point | With standalone CDP / Personalize | In the demo organization (embedded only) |
|---|---|---|
| 1. The head reads Memorith server-side | Works | **Works.** Needs only Memorith's API key |
| 2. `memory*` traits, written by the CDP Sync Worker | Guest data extensions through the Guest REST API (client key + API token) | **Not as data extensions** (no Guest REST API). Through the `event` sink instead: a `MEMORITH_TRAITS` custom event with the trait snapshot, sent through the Edge proxy for the visitor's browser id; or the `profileImport` sink for identified profiles. Spike S1 (2026-12-04): the event shows on the profile at once and a custom condition reads it; profile import is the route that shows memory as profile extensions in the SitecoreAI UI |
| Page builder audiences on `memory*` keys | Audience conditions | **Through a custom condition** (server-side JavaScript over the visitor). With the `event` sink it reads the latest `MEMORITH_TRAITS` event from `profile.sessions` (`customData.ext`): **works** (S1, 2026-12-04). With profile import it reads `profile.extensions` |
| Reading the profile back | Guest REST API (client key + API token) | **Through a headless personalization**: Edge `callFlows` with `friendlyId` and `browserId`, no credentials, about 0.8 s from a server (2026-12-09). `siteId` must be the site's analytics identifier (`skywings`; `default` answers 404). A template sees the whole profile, including `profile.traits.affinities` and the `MEMORITH_TRAITS` events' `customData`, so one can also check what the CDP Sync Worker wrote. `visitor_inspector` shows that a `MEMORITH_TRAITS` event arrived (type, name, time) but not its values, so that check uses its own template, `memorith_traits` from [`memory-traits.js`](../../samples/verticals/travel/sitecore/personalizations/memory-traits.js), on Live since 2026-12-09 (step 5 of [setup A](#sitecoreai-setup-for-memory-in-cdp-spike-s1)) |
| 3. Personalize Connection in a decision model | Personalize decisioning | **Not available.** Sitecore's FAQ: embedded personalization includes no API access to Personalize |
| 4. Triggered experience / webhook | Personalize triggered experiences | **Not available**, for the same reason |
| `MEMORY_FACT_LEARNED` custom event | CDP Stream API with the client key | Through the Edge proxy, also from a server (accepted, 201) |
| Affinities | — | Scored only from views of pages tagged in Optimization › Affinities; no API. Used in the demo only if spike S1 shows them clearly in the SitecoreAI UI |

The route for act 3's Page builder variant (T4.2, T4d.8), decided in [ADR-0018](../adr/0018-memory-into-embedded-cdp-as-events.md):
- **Custom event + custom condition** (verified in spike S1; **the demo's route**): the CdpSync worker's `event` sink sends `MEMORITH_TRAITS` through the Edge proxy for the visitor's latest browser id, and a custom condition reads the latest one from the visitor's sessions. For a trait with listed `values`, the event carries the type, not the fact's wording ("family 2+2" → `family`), so the condition compares exact values; it also accepts the value as a whole word of a longer one. "Forget this" sends a new snapshot with the key empty. It works at once, but on the profile it is just an event in the session list. Worker settings: `Cdp:Sync:Enabled=true`, `Cdp:Sinks:0=event`, `Cdp:Events:ContextId` (the Live context ID) and `Cdp:Events:SiteId=skywings`.
- **Profile extensions through Profile import** (proposed, not built; would need a new ADR): the `memory*` values become fields of the SitecoreAI profile, shown in the profile, the Profile schema and the audience builder, so memory is visible **as a SitecoreAI feature**. Profile import needs an identifier, so Memorith first gives the anonymous visitor a pseudonymous one with an IDENTITY event. Sitecore's example batches take about a minute.
- **Head-side variant:** the head picks the hero itself from Memorith's read (integration point 1). Always works, but the audience no longer lives in Page builder.
- **Standalone CDP / Personalize** (a client's licensed tenant): data extensions, a Personalize custom condition and a Connection, as designed. Used only for a **recorded video segment**, not the live demo.

Found by the Skywings repository on 2026-12-09 (SE Inspect, task S5):
- **Identity resolution needs identity rules in SitecoreAI.** The demo tenant has "Email address" (`email`) and "SkyWings Membership ID" (`membershipId`). With a rule, an IDENTITY event identifies the visitor within about 20 s; an identity sent **before** its rule existed is never resolved later. If Memorith ever sends identities with its own provider (for example `memorith`, setup B), that provider needs a rule first.
- **`street` must be a string.** An IDENTITY event with an array `street`, as Cloud SDK types it, makes the embedded CDP answer HTTP 500 and drop the whole event.
- **The browser id can change on a first visit.** The page is cached without the cookie, so Cloud SDK creates an id; then the personalize middleware creates a second one on the first `_next/data` request and overwrites the cookie. The site reads the browser id when it sends an event and never caches it. In Memorith the first view can land on a guest of its own, and the CDP Sync Worker's `MEMORITH_TRAITS` follow the guest's latest browser id, so they reach the id the visitor keeps (architecture risk #26).

| Kind | Sitecore fields | Use in Memorith |
|---|---|---|
| `destination` | Title, ShortDescription, Content, Country, Continent, Label (for example Beach), Rating, NumberOfReviews, Temperatures, TripDuration, TripPeriods. Flight Info: Airports, Price, FlightTime, DirectFlights. Quick Facts: Visa, TimeZone, Currency, Language. Linked: Activities, Weather, TravelTips, Hotels, Highlights. **Added (T4d.2):** `DirectFromDXB` (checkbox), `FlightHoursFromDXB` (number), `PriceFromUsd` (number), `Seasons` (multi-value: spring, summer, autumn, winter), `FamilyFriendly`, `Romantic` (checkboxes) | Embedding text: title, descriptions, label, continent, activities. Categories: Label, Continent. Price: `PriceFromUsd` (the "from $799" text stays in attributes). Filterable: `directFromDXB`, `seasons`, `familyFriendly`, `romantic`, `continent`, `label` |
| `hotel` (hotel option of a destination) | Title, Description, PopularOptions, PriceRange (free text, local currency). **Added (T4d.2):** `FamilyFriendly`, `AdultsOnly`, `VegetarianFriendly`, `KidsClub` (checkboxes) | Related to its destination through the destination's `Hotels` field. The Edge source writes the destination's id into each hotel option as `destinationId` (T4d.3), which `ContextRelation` uses, and reads only the options a destination links (`LinkedOnly`). Filterable: the four new flags. No page of its own: its URL is the item path under `/Data/Hotels` |

### SitecoreAI setup for memory in CDP (spike S1)
Steps done in the SitecoreAI UI by the team; Memorith's side runs from `Memorith.Workers cdp-check`. Results are recorded in architecture risk #25.

**A. Custom event + custom condition** (verified 2026-12-04)
1. Send a trait snapshot for a test browser: `cdp-check --browser <browserId> --trait memoryTravelParty=family [--trait memoryDiet=vegetarian]`. The browser id is the value of the site's `sc_<Live context id>` cookie.
2. In **Performance › Profiles**, open the visitor: the session's events list `MEMORITH_TRAITS` with the values under `customData.ext`.
3. In Page builder, on the page to personalize (the home hero), create a variant with a **custom condition** and paste [`samples/verticals/travel/sitecore/conditions/memory-trait-event.js`](../../samples/verticals/travel/sitecore/conditions/memory-trait-event.js). Its parameter *expected value* is `family` or `couple`. The CDP sync sends only the party type (`solo`, `couple`, `family` or `friends`, the travel pack's trait `values`), even when the fact says "family 2+2"; the script also accepts it as a whole word of a longer value. Make one variant for each, and publish. The script reads the latest `MEMORITH_TRAITS` event from `profile.sessions` (SitecoreAI exposes the visitor as `profile`) and its values from `customData.ext`. Paste it without comments: the condition editor rejected a version with `//` comment lines as a syntax error (the whole-word version was accepted on 2026-12-09).
4. Open the site in the browser with that id: the variant shows. Send `--trait memoryTravelParty=couple` and reload: the couple variant shows.
5. **Checking traits without the Profiles UI** (set up on the demo tenant, verified on 2026-12-09): a headless personalization with the friendly id `memorith_traits` on the `skywings` site, with [`samples/verticals/travel/sitecore/personalizations/memory-traits.js`](../../samples/verticals/travel/sitecore/personalizations/memory-traits.js) as its API response template, published to Live. On another tenant, create it the same way. Then `cdp-check --browser <browserId> --read` prints the latest `MEMORITH_TRAITS` snapshot (`latest.traits`) and the ten newest events. The call behind it is `POST https://edge-platform.sitecorecloud.io/v1/personalize/v2/callFlows?siteId=skywings`, with the header `x-sitecore-contextid: <Live context id>` and the body `{"clientKey":"","channel":"web","pointOfSale":"default","browserId":"<browserId>","friendlyId":"memorith_traits"}`. After "forget this", the key is empty in `latest.traits`. Use it to confirm what the CdpSync worker's `event` sink wrote (T4.2). `--personalization <friendlyId>` runs another template, such as `visitor_inspector`.

**B. Profile extensions through Profile import** (proposed, to test)
1. **Identity rule:** add a rule for the provider `memorith` in SitecoreAI's identity rules. Memorith never sends a raw email (it keeps only hashes), so it identifies a profile by a pseudonymous id of its own.
2. **Profile schema:** **Optimization › Profile schema › Extensions › Add field**: key `memoryTravelParty`, type string; the same for `memoryDiet`. Click **Save**, then **Publish Schema**. A key can't be renamed later.
3. **Import credentials:** **Performance › Settings › Profile import › Credentials** gives the API endpoint and an API key. They go in the AppHost user-secrets as `Cdp:Import:BaseUrl` and `Cdp:Import:ApiKey`, never in the repository. (Done for the demo tenant on 2026-12-04; the key answers `GET /v1/batches`.)
4. Memorith sends an IDENTITY event for the test browser with the identifier `memorith` / `<pseudonymous id>`, then imports one record: `{"recordType":"profile","identifiers":[{"provider":"memorith","id":"<pseudonymous id>"}],"extensions":{"memoryTravelParty":"family"}}`.
5. Check:
   - the batch status (`COMPLETED`) and how long it took;
   - the visitor's profile in **Performance › Profiles** shows `extensions.memoryTravelParty`;
   - the audience builder offers the field under **Profile › Extensions**;
   - a custom condition can read `profile.extensions.memoryTravelParty`.
6. "Forget this" imports the key as `null`, which deletes the field. A batch uploaded as `operationType=DELETE` could hard-delete a test profile. That isn't built, and the demo reset uses a new browser id instead.

**C. Affinities** (set up on the demo tenant and tested on the live site on 2026-12-10, with the act-1 beach variant)

What they would show: in act 1, SitecoreAI's own affinities show *what* Anna clicked (`travelstyle = beach`); in act 3 the same profile shows Memorith's memory traits with *why* (family, a vegetarian partner). Memorith doesn't write affinities: the pages' tags drive them.
1. In SitecoreAI, open **Optimization › Affinities** and select the `skywings` site.
2. Select each destination page, click **Add affinity**, fill in **Affinity name** and **Affinity value**, and click **Save**. Names and values allow only lowercase a–z, 0–9 and `_`; at most 10 affinities per page; one name can repeat with different values. No publish is needed: scoring starts once a page is tagged. The demo tenant's tags:

   | Page | `travelstyle` | `continent` |
   |---|---|---|
   | Bali, Maldives, Phuket | `beach` | `asia` |
   | Paris | `romantic` | `europe` |
   | Barcelona, London | `city` | `europe` |
   | New York, Vancouver | `city` | `north_america` |
   | Singapore, Tokyo | `city` | `asia` |

   `romantic` is on Paris only: in act 1 Anna views only Bali and the Maldives, and a second `travelstyle` value on them would tie with `beach`.
3. In a new incognito window, open the live site and view the Maldives and Bali two or three times each, then London once.
4. Check the visitor (the browser id is in the console line `[CDP] browserId:`) in the Skywings SE Inspect panel, or in **Optimization › Profiles**:
   - whether the overview shows **Top affinities** with `beach` first;
   - whether the profile's JSON has scores under `traits.affinities` (a custom condition reads `profile.traits.affinities.travelstyle.beach.score`).
   Scores update in near real time during the session, are saved to the profile when it ends, and are kept for up to 30 days.
5. Optional, act 1: on the home page, a variant **Affinity: beach** with the built-in **Top Affinity** condition (*Affinity name* `travelstyle`, *Affinity value* `beach`) and the hero pointing at `Data/Hero Banners/Beach Banner` ("Your Beach Is Calling"). Order it **below** Memory: family and Memory: couple, so that in act 3 the memory variant wins over Anna's beach score.

## Demo scenario
Layout: the site on the left, the **Memory Inspector** on the right. The inspector is the Admin guest explorer's live mode: facts appear as they are learned, with category, source and time. The persona is **Anna, flying from Dubai (DXB)**.

The inspector (T4d.7) is an Admin page that needs a staff account with at least the Viewer role. It fits half of a 1080p screen, and a change it hasn't shown yet appears at the top of its feed within one poll (`Admin:Inspector:PollInterval`, 2 s by default). Open it in one of three ways:
- `/inspector/{tenantId}` follows the tenant's most recently seen guest (personas excluded). It switches by itself when a newer visitor arrives, so this is the link for the demo.
- `/inspector/{tenantId}?kind=browser_id&value={browserId}` waits for that visitor's first event, then shows them. After the act 5 login it follows the merge into the identified guest.
- `/inspector/{tenantId}/{guestId}` shows one guest; the guest page's **Live inspector** button opens it.

Each guest it opens writes one `admin_access_log` row, and polling adds no rows. A Viewer sees free text masked (phone numbers, emails), which suits a projected screen.

| Act | What the audience sees | Memorith features | Tasks |
|---|---|---|---|
| 1. The site knows nothing | An anonymous visitor sees the standard hero and views Bali and the Maldives. The VIEW events reach CDP (in the embedded setup: the site's Overview → Analytics). "CDP knows *what*, not *why*" | Events forwarded by the head; behaviour aggregates on destination categories | T4.3, T4d.6 |
| 2. A talk with the consultant | In the chat: "This summer: me, my husband and two kids aged 5 and 8. My husband is vegetarian. We were in Bali last year. We can't manage layovers over 2 hours." The inspector shows the new facts: travel party family 2+2, partner diet vegetarian, visited Bali 2025, max layover 2 h, season summer | Assistant endpoint; CHAT signals; `extraction.v3` + travel pack; `about = companion` | T4d.5, T3c.2, T4d.7 |
| 3. The site rearranges itself | The site shows a family destination with a direct flight from DXB. Bali is gone. Hotels with a kids club and a vegetarian menu come first, and a "Why we suggest this" block explains why. Then the visitor's profile in SitecoreAI with the `MEMORITH_TRAITS` event (`memoryTravelParty = family`), and a Page builder variant chosen by a custom condition on it | Fact rules; item kinds; destination → hotel context; explanations; CDP Sync | T3c.4, T3c.5, T4.2, T4d.8 |
| 4. Life changes (the main "wow") | "The kids are staying with grandma; it's just the two of us for our anniversary." The fact is **superseded**, and the site switches to romantic, adults-only options | Write cycle UPDATE (`is` is single-valued); occasion intent with an expiry; profile hash → new cache key | T3c.5, T4d.4 |
| 5. Another device, and "forget this" | Anna logs in on a phone; IDENTITY merges the profiles and her memory is there. "Forget that my husband is vegetarian" removes the fact from memory and from CDP | Identity merge; `retracts` → DELETE; trait removal in CDP | T4.5, T4.2, T4d.6 |
| 6. An agent for the marketer | Claude (or Cursor) with Sitecore Marketer MCP (`https://marketer.sitecorecloud.io/mcp/marketer-mcp-prod`) and the Memorith MCP server, asked: "From the memory aggregates, create a home-page personalization for the largest new segment." A hero variant appears in Page builder ([script below](#act-6-script); MarketingIQ MCP optional) | Insights endpoint (aggregates only, minimum group size); Memorith MCP | T4d.9 |

Acts 3 and 5 show CDP: the `memory*` traits on the visitor, the Page builder variant chosen by them, and their removal on "forget this". In the demo organization they travel as custom events through the Edge proxy ([the embedded setup](#what-the-embedded-cdp-and-personalization-mean-for-memorith)); the memory, ranking and explanation parts of those acts don't depend on CDP. A recorded video segment shows the same traits as guest data extensions in a standalone CDP and Personalize tenant.

- **Bonus:** split screen, with two memories, one page and two different sites.
- **Safety net:**
  - a reset script that erases the demo visitors' memory and clears their `memory*` traits ([runbook step 10](#installation-runbook)), and SE Inspect's **New visitor** (S5) for a new browser id (an embedded CDP profile can't be deleted by API);
  - a pre-recorded video of every act;
  - deleting the agent-created variant after the demo (T4d.10).

### Act 6 script
**An agent for the marketer:** about 2.5 minutes, plus about 40 seconds with the optional MarketingIQ insert. The script assumes every subscription is in place and everything is configured. Steps 5 and 6 are the optional insert; without it, the act goes from step 4 straight to step 7.

Act 6 needs two MCP servers:
- **Memorith MCP** finds the segments. It reads only aggregates: counts of visitors per trait value (T4d.9).
- **Sitecore Marketer MCP** creates the personalization variant (`get_perso_ver_by_page`, `get_perso_cond_tmpls`, `create_perso_version`). It creates no content.

**Sitecore MarketingIQ MCP** (`https://marketingiq.sitecorecloud.io/mcp`) is optional. It can't configure personalization or switch a component's datasource. It can:
- write to the brand context (Markdown files, for example in an Audiences folder);
- write copy in the brand voice (`ask`, which cites the files it used as sources).

**Screen:** Claude Desktop on the left, with the Memorith and Sitecore Marketer connectors (plus MarketingIQ for the insert). Page builder on the right, with the Skywings home page.

1. **Lead-in** (presenter): "So far, memory has worked for one visitor. Now let's take the marketer's view. They don't read anyone's profile; they ask an agent what memory has learned about visitors as a whole."
2. **Prompt** (kept in `samples/verticals/travel/agent/act6-prompt.md`, T4d.9):
   > From Memorith's memory aggregates for the last 7 days, find the largest new visitor segment that our home page doesn't personalize for yet, and create a home-page personalization variant for it on the Memorith memory condition. Don't create or change any content.
3. **Claude reads memory** (Memorith MCP `list_memory_segments(since: 7d)`) and shows a table, for example:

   | Trait | Value | Now | A week ago |
   |---|---|---|---|
   | travelParty | family | 48 | 41 |
   | travelParty | couple | 40 | 35 |
   | travelParty | **friends** | **35** | **4** |
   | occasion | anniversary | 22 | 18 |

   Presenter: "Only counts, no names. Memorith never returns a group below its minimum size."
4. **What the home page already has** (Marketer MCP `get_perso_ver_by_page`): *Memory: family*, *Memory: couple* and *Affinity: beach*.
   - Claude: "The largest new segment is groups of friends: 35 visitors, up from 4, and there's no variant for them."
   - `segment_trend(travelParty=friends)` shows the daily growth.
5. *(Optional)* **Audience in the brand context**: see the insert below.
6. *(Optional)* **Copy in the brand voice**: see the insert below.
7. **The personalization variant** (Marketer MCP):
   1. `get_perso_cond_tmpls` finds the condition template *Treveler Type* (`treveler_type`).
   2. `create_perso_version` creates the variant: home page, audience *Memory friends*, *expected value* `Friends`.

   The agent creates no content: the friends banner is prepared beforehand (see Preparation). Marketer MCP can't assign a banner to a new variant the way Page builder does (rehearsal 2026-12-27; details in [`act6-prompt.md`](../../samples/verticals/travel/agent/act6-prompt.md)).
8. **Page builder:** the presenter refreshes it, and *Memory friends* now sits next to family and couple. The presenter selects the variant's Hero Banner, changes its content item to the prepared friends banner, previews, and publishes **themselves**: "The agent prepared it; the decision stays with the marketer."
9. **Live check:** in a second tab, SE Inspect → **New visitor**. In the site chat: "There are four of us, all friends, looking for a fun week away in October." The presenter reloads the home page, and the new hero shows. Presenter: "From visitors' conversations to a new personalization, with no manual analysis and no access to personal data."

**Fallback:** the recorded act-6 video (T4d.10).

#### Optional insert: MarketingIQ MCP (steps 5 and 6)
The insert needs the MarketingIQ connector. Add this to the prompt: *"Add the segment as an audience to the Skywings brand context, and ask MarketingIQ for the hero copy."* MarketingIQ's `ask` runs only when the user asks for MarketingIQ explicitly.

5. **Audience in the brand context** (MarketingIQ `fetch`, then `prepare_change`):
   - Claude shows the plan: create `Audiences/Friend groups (from memory).md`, with the segment's size, its growth and "source: Memorith aggregates".
   - The presenter clicks **Approve**, and `create_entity` applies the plan.
   - Presenter: "Now every SitecoreAI agent knows this audience. Memory has become part of the brand knowledge."
6. **Copy in the brand voice** (MarketingIQ `ask`). Claude asks MarketingIQ for a headline, a subline and a button for the "groups of friends" audience. MarketingIQ writes them from the brand context and cites its sources, for example:
   > **Headline:** Your crew. Your getaway.
   > **Subline:** Villas, city breaks and island weeks made for travelling together.
   > **Button:** Plan a group trip
   > *Sources: Messaging/Tone of voice.md, Audiences/Friend groups (from memory).md*

   The presenter points at the *Sources* line: "The copy builds on the audience the agent added a minute ago: memory, then brand knowledge, then content."

   The copy stays in the chat: the agent creates no content, and the prepared friends banner keeps its text.

#### Preparation
- Claude Desktop connectors:
  - Memorith MCP, pointing at the demo host through ngrok, with a key scoped `insights:read` (setup: [`samples/verticals/travel/agent/README.md`](../../samples/verticals/travel/agent/README.md));
  - Sitecore Marketer MCP;
  - MarketingIQ MCP, for the insert only.
- Our custom JS condition ([`memory-trait-event.js`](../../samples/verticals/travel/sitecore/conditions/memory-trait-event.js)) is the condition template *Treveler Type* (`treveler_type`) with an *expected value* parameter (Family, Couple, Friends, Solo; checked 2026-12-27).
- The friends banner exists in `Data/Hero Banners`: a Hero Banner item with the image `/sitecore/media library/Images/friends-beach`, made once and kept between rehearsals.
- Data: the `friends` segment has to grow during the week. Synthetic guests don't count, so this needs real sessions, a lower `Insights:MinGroupSize` for the `travel` tenant (`Insights:Tenants:{tenantId}:MinGroupSize`, at least 2; the demo host sets 5 in `appsettings.demo-host.json`), or both. Counts start when the Insights recorder first runs on the demo host; `backfill-insights --tenant travel` dates existing memory from each guest's last change. `demo-reset.ps1` erases guests, and their segment history goes with them. Chat runs spend LLM tokens, so agree on the budget first.
- For the insert: a Skywings brand context exists, and the organization has AI services enabled and the Gen AI addendum signed.
- Reset after each rehearsal, by hand (`demo-reset.ps1` prints a reminder):
  - the *Memory friends* variant (keep the friends banner);
  - the brand-context file, if the insert ran.

#### To verify with real access
- **Marketer MCP (blocker B11):**
  - ~~whether `get_perso_cond_tmpls` lists the custom condition, and whether it takes the parameter~~: checked 2026-12-27 through Marketer MCP in Claude Code. It lists *Treveler Type* (`treveler_type`) with *expected value* = `Family`, `Couple`, `Friends` or `Solo`, and `get_perso_ver_by_page` shows the home page's family and couple variants on it. Rehearsed 2026-12-27: `create_perso_version` creates the *Memory friends* variant; assigning its hero needs Page builder;
  - the rate limit of 50 requests per 10 s; the script stays well under it.
- **MarketingIQ MCP (the insert only):**
  - whether it can write to the Audiences folder;
  - whether both Sitecore connectors work side by side in one client (each has its own OAuth sign-in and choice of organization and tenant).
- **MarketingIQ MCP's documented limits:**
  - no personalization and no A/B tests;
  - no datasource switching;
  - changes apply only through an approved plan, and it doesn't publish;
  - analytics covers the past two months, returns IDs without names, and is still rolling out.

### Timing budget
These are the targets to rehearse against:
- a chat turn reaches the inspector within **10 s**;
- the next page view reflects the new facts.

The demo tenant therefore runs with:
- `Extraction:Mode = Eager`, so an anonymous visitor is extracted at once rather than parked until they return;
- `Ingestion:Batch:MaxSignals = 1`, so every chat turn closes its batch;
- the batch timer at its default.

Both values are in `samples/verticals/travel/appsettings.travel.json`. The scenario test `TravelScenarioTests` (T4d.4) plays acts 2, 4 and 5 with that file, from Anna's persona ([`personas/anna-dxb.json`](../../samples/verticals/travel/personas/anna-dxb.json)), through the assistant endpoint on the synthetic fixture. Act 5 runs on a second browser id after a login on both devices, so the phone's visitor merges into the laptop's (T4.5) before "forget this". After each act it checks the facts, the ranking and its explanation, and the `memory*` traits.

The new facts change the profile hash, so the next recommendation read misses the cache and computes inline (no LLM).

## Integration points
1. **Next.js middleware / server route.** It reads facts and recommendations from Memorith for the Cloud SDK guest (server-side, with the API key) and passes them to server components. It also forwards Cloud SDK events with the item id. This is the integration kit from T4.3; the Skywings wiring is T4d.6.
2. **`memory*` traits in CDP.** The CDP Sync Worker writes them through a trait sink (T4.2): in the demo organization as `MEMORITH_TRAITS` custom events through the Edge proxy, read by a Page builder custom condition; on a standalone CDP as guest data extensions (`/v2.1/guests/{guestRef}/extensions/...`, T4.1), also usable in Personalize audiences and decision models.
3. **Personalize decision model → Data Systems connection.** Personalize calls Memorith itself. **Limit:** `${guest.*}` cannot be used in the connection's URL, headers or body, so passing the guest must be verified (T4.4). Until then, point 2 drives audiences. Needs standalone Personalize; not available in the demo organization.
4. **Triggered experience / webhook.** An event (for example `ORDER_CHECKOUT`) asks Memorith to refresh the guest (`POST /v1/webhooks/personalize`). Needs standalone Personalize; not available in the demo organization.

CDP events involved:
- VIEW (automatic);
- IDENTITY;
- ADD, CONFIRM, CHECKOUT / ORDER_CHECKOUT, mapped by the travel pack's event aliases;
- `MEMORITH_TRAITS`, the trait snapshot sent by the CDP Sync Worker's `event` sink;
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
   - Use the template ("Use this template") to create your own repository, and keep it **private**: the deployment reads `jssDeploymentSecret` from `xmcloud.build.json`.
   - Replace `jssDeploymentSecret` in `xmcloud.build.json` with your own (the template's value is public).
   - Leave everything else as the template ships it: all five rendering hosts are enabled, and all five sites are installed (Forma Lux, Essential Living, Nova Medical, Skywings, Gridwell). The demo uses only Skywings.
     - `enabled: false` only skips building a front end; the site's items are installed anyway.
     - To install only Skywings, you would also have to trim `postActions.scsModules` and the other sites' includes in `common.module.json`. A Skywings-only setup was tried first and reverted.
2. **Deploy.**
   - Cloud Portal → Deploy → Create environment → GitHub repo / branch → Build and deploy. Allow longer than 20–40 min: it builds five Next.js apps.
   - Check the deploy items and SCS post-actions in the log.
   - If split deployment is on, add the `travel` editing host by hand. It deploys **separately**: **Create deployment** rebuilds only the CM (items and SCS post-actions; its log has no `npm` or `next build` step). After a change to the travel app's components, deploy the editing host as well, from the environment's editing host. Otherwise Page builder lists a new rendering but refuses it as "not implemented for the current editing host" (found with Skywings S6, 2026-12-11).
   - *Notes from the first install (2026-12-03):*
     - **Editing host:** the wizard asks for one editing host. Enter the rendering host key `travel`; it needs no custom environment variables. One editing host serves one vertical, so the other four sites appear in SitecoreAI but don't open in Page builder.
     - **Sitecore Search:** the first build failed, because Search's `WidgetsProvider` throws `{discoverDomainId} has not been provided` when the `NEXT_PUBLIC_SEARCH_*` variables are empty. The travel app then learned to skip Search when it isn't configured (`isSearchEnabled` in `src/constants/search.ts`). Later the same day it moved to SitecoreAI's embedded search, which has no provider and needs only `NEXT_PUBLIC_SEARCH_INDEX_ID` (step 6).
3. **SitecoreAI.**
   - Check `/sitecore/content/industry-verticals/skywings`, and open the Skywings site in Page builder.
   - **Assign the Analytics identifier** (Channels → SkyWings → Settings → Site hosts → `skywings` → Analytics and personalization, one identifier per site language). The site came in through serialization and may not get one automatically. This identifier is the `siteId` of the Edge event and personalization calls (`Cdp:Events:SiteId`).
   - **Publish** the whole site to Experience Edge.
   - *Notes from the first install (2026-12-03):*
     - **Analytics identifier:** it was assigned automatically (`skywings`). The site's **Overview** tab shows it in the Analytics card. To see or change it, open Settings → **Site hosts** → `skywings` → **Analytics and personalization**, where English is assigned `skywings` (session timeout 30 minutes). The Settings page has no section for it outside a site host.
     - **Host name:**
       - All five sites ship with host name `*`, and the Content SDK resolver takes the first match, so the travel app would serve Forma Lux.
       - Set Skywings' **Hostname** to `localhost|*.vercel.app`: in Content Editor, `/sitecore/content/industry-verticals/skywings/Settings/Site Grouping/skywings`.
       - Add any custom domain with `|`.
     - **Publish:**
       - Content Editor has only **Publish item**. Run it on `industry-verticals`, with subitems, related items, all languages and Smart publish.
       - Until this first publish, Edge Live has no schema (`The field 'site' does not exist on the type 'query'`), so the Vercel build fails.
   - *Note from T4d.2 (2026-12-09):* **after a deploy that changes existing items, republish the site.** The first publish after T4d.2's deploy carried the new items but not the edits to existing ones: the nine upstream destinations and the existing hotel options had `null` for the new fields, and the old flight text. A republish of the Skywings content fixed it. Don't rely on an incremental publish.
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
     - `PERSONALIZE_MIDDLEWARE_CDP_TIMEOUT=2000`;
     - `PERSONALIZE_MIDDLEWARE_EDGE_TIMEOUT=2000`.
   - Set the site's hostname in SitecoreAI.
   - *Notes from the first install (2026-12-03):*
     - **URL:** https://sitecore-memory-demo-nine.vercel.app.
     - **Variables:**
       - Use the **Live** context ID for both `SITECORE_EDGE_CONTEXT_ID` and `NEXT_PUBLIC_SITECORE_EDGE_CONTEXT_ID`, plus `NEXT_PUBLIC_DEFAULT_SITE_NAME=skywings` and `NEXT_PUBLIC_DEFAULT_LANGUAGE=en`.
       - No editing secret and no `NEXT_PUBLIC_PERSONALIZE_SCOPE` (no `PAGES_PERSONALIZE_SCOPE` is set).
       - `NEXT_PUBLIC_SEARCH_INDEX_ID` once the search source exists (step 6). It is inlined at build time, so redeploy after setting it.
       - Set `NEXT_PUBLIC_BASE_URL` for **Production** only.
     - **Vercel's environments** (Production, Preview, Development) are its own branch deployments; they have nothing to do with Sitecore's Preview and Live context IDs.
6. **Search (SitecoreAI's embedded search).** Optional; without it the Destinations page shows a placeholder.
   - In SitecoreAI, create a search source of type **Content source** (not Site or Push source) on `/sitecore/templates/Project/industry-verticals/Pages/DestinationPage`.
   - **Fields:**
     - Include Title, ShortDescription, Image, Label, Country, Continent, Rating, Price, Temperatures, TripDuration and TripPeriods.
     - Make Title, ShortDescription, Label, Country and Continent searchable, and Title and Rating sortable.
     - Leave out Content, the flight fields, the linked-content multilists, Quick Facts and metadata.
   - **Advanced:** turn on Fuzzy search only. Autocomplete and Result preview need the suggest endpoint, which Content SDK 1.x doesn't call. Semantic reranking is left off so the results are predictable next to Memorith's ranking.
   - Set the **Search source ID** as `NEXT_PUBLIC_SEARCH_INDEX_ID` on Vercel (and in `.env.local`).
   - **Check** with the request in the Skywings README ("Search configuration"): `POST https://edge-platform.sitecorecloud.io/v1/search?sitecoreContextId=<client context id>` with `{"config":{"id":"<source id>"},"query":{"keyphrase":"bali"}}`. An unknown ID returns `404 no search index found for config …`.
   - *Notes from 2026-12-03:*
     - The search source ID is what Edge takes as `config.id`.
     - Documents carry the template field names plus `sc_item_id` (upper case, no dashes), `sc_locale` and `sc_path` (relative to the site, e.g. `/Destinations/Bali`).
     - Checked on a production build: keyphrases (`beach`, `europe`), typos (`balli`), sorting by Rating and Title, paging, the header preview and "Load more".
7. **Smoke test.**
   - The Cloud SDK cookie is set, and requests go to `edge-platform.sitecorecloud.io`.
   - A guest with a VIEW appears in CDP → Guests.
   - A test hero variant made in Page builder is visible on Vercel.
   - *Notes from the first install (2026-12-03), all passed on the live site:*
     - **Cookies:** they are `sc_<Live context id>` (the browser id) and `sc_<Live context id>_personalize`, on the site's domain; the browser id stays the same across reloads.
     - **Event payload:** VIEWs go to `edge-platform.sitecorecloud.io/v1/events` with `siteId=skywings`. In Cloud SDK 0.5.8, `pos` and `client_key` are empty in the payload; Edge fills them in from `sitecoreContextId` and `siteId`.
     - **Without a CDP app** (embedded only): check that VIEWs arrive in the site's **Overview → Analytics** card instead of CDP → Guests.
8. **Memorith side** (after the smoke test):
   - record the CDP client key, point of sale and API credentials as secrets (resolves blocker B4). *Done 2026-12-03: the embedded CDP's client key and API token ("CDP QA", region EU) are in the AppHost user-secrets: `dotnet user-secrets set "Cdp:ClientKey" <key> --project src/Memorith.AppHost`, likewise `Cdp:ApiToken` and `Cdp:BaseUrl` (`https://api-engage-eu.sitecorecloud.io`). Events through the Edge proxy need no point of sale. See [the embedded setup](#what-the-embedded-cdp-and-personalization-mean-for-memorith);*
   - create the `travel` tenant and its API keys (`create-api-key`);
   - point `Catalog:Source = edge` at the environment (T4d.3): `samples/verticals/travel/catalog.edge.settings.json` holds the demo environment's ids (the `Destinations` item `fccdbc60-12fe-4d07-8479-cc511790409e`, the `Data/Hotels` item `e547a073-73a7-47a4-b23f-f4de8100bb57`, the destination template `b79b5166-c106-4f82-a8ca-11cec6032d52` and the hotel template `757a5048-08e4-400c-82c7-4da989eb5f7c`; another environment changes them), and set the Delivery API key (`Catalog:Edge:ApiKey`) or the live context ID (`Catalog:Edge:ContextId`, the same value as the head's `SITECORE_EDGE_CONTEXT_ID`) as a secret, never in the file: `dotnet user-secrets set "Catalog:Edge:ContextId" <id> --project src/Memorith.AppHost`;
   - run `sync-catalog --tenant travel`, and check that every destination and hotel option is imported and each hotel option has its `destinationId`. Expect **10 destinations and 48 hotel options** (checked with the same queries on Edge Live, 2026-12-09): `Data/Hotels` holds 49 items of the hotel template, but `Luxury Resorts` (`6852ef77-c693-4163-aa51-d492884c9728`, from upstream Release 3.0) sits directly under it and no destination links it, so `LinkedOnly` skips it;
   - record a few Edge responses (no secrets) and replace the synthetic ones in `tests/Memorith.Connectors.Sitecore.ExperienceEdge.Tests/Responses/`;
   - load the travel tenant's settings (T4d.4): `dotnet run --project src/Memorith.AppHost -- --Settings "samples/verticals/travel/appsettings.travel.json;samples/verticals/travel/catalog.edge.settings.json"`. The second file switches the catalog from the synthetic fixture to Experience Edge; leave it out to rehearse on the fixture. What the files hold and how to turn on the CDP sync: [`samples/verticals/travel/README.md`](../../samples/verticals/travel/README.md).
9. **Demo host: the local stack behind ngrok** (decided 2026-12-10). The Vercel site calls Memorith server-side, so Memorith only needs one public HTTPS URL for the API. For the demo, that URL is an ngrok tunnel to the AppHost on the presenter's laptop. There is no cloud host. Vercel's container runtime and Daemons were considered and rejected: they are in beta, they scale to zero, and they don't fit Blazor Server. Production hosting stays with T5.4.
   - **Once:**
     - Docker Desktop is running, and ngrok is installed and signed in (`ngrok config add-authtoken <token>`).
     - The ngrok account's free **static domain** is `gwenda-includible-untidily.ngrok-free.dev`. A free account has one, and `ngrok http` uses it without `--url`. The URL never changes, so Vercel is set up only once.
     - Turn on the CDP sink's secret, the same Live context ID as `Catalog:Edge:ContextId`: `dotnet user-secrets set "Cdp:Events:ContextId" <Live context id> --project src/Memorith.AppHost`.
   - **Start the stack:**
     ```bash
     dotnet run --project src/Memorith.AppHost -- --Settings "samples/verticals/travel/appsettings.travel.json;samples/verticals/travel/catalog.edge.settings.json;samples/verticals/travel/appsettings.demo-host.json"
     ```
     - The third file turns on the scheduled catalog sync (it runs on start, then hourly) and the CDP sync, and lowers the Insights minimum group size for the `travel` tenant (`01a25b8e-…`, the tenant id in this laptop's database) to 5, so act 6 has segments to show (decided 2026-12-27).
     - Postgres keeps its data in the Docker volume `memorith-postgres-data`, so the tenant, its keys and the visitors' memory survive restarts.
   - **The key:** the `travel` tenant has two active Skywings keys, both with every scope including `ask:write`: `skywings-local` for the site's `.env.local`, and `skywings-vercel-2` for Vercel only. The older keys (S1–S4 and `skywings-vercel`) were revoked on 2026-12-10, because they lacked `ask:write`. To replace a key, create one with `create-api-key --tenant travel --name <name>` against the local database, and once the site uses it, set the old key's `revoked_at` (there's no revoke command yet). A third key, `demo-reset` (created 2026-12-11), has only `guests:erase` and is for the reset script (T4d.10); it never goes to the site. The database is reachable from the host only as `127.0.0.1` (not `localhost`), on the port `docker port` shows for the `postgres-*` container; the port changes whenever the AppHost restarts.
   - **Open the tunnel:** `ngrok http 5125 --url https://gwenda-includible-untidily.ngrok-free.dev`.
     - `5125` is the `api` resource's fixed `http` port.
     - Only the API is exposed. Admin and the Aspire dashboard stay local.
     - Everything under `/v1` needs an API key. `/health/*` and `/openapi/v1.json` are anonymous and reveal no data.
   - **Vercel** (Skywings project, Production and Preview):
     - `MEMORITH_API_URL=https://gwenda-includible-untidily.ngrok-free.dev`;
     - `MEMORITH_API_KEY`;
     - `NEXT_PUBLIC_MEMORITH_ENABLED=true`.

     Then redeploy, because `NEXT_PUBLIC_*` values are inlined at build time.
   - **Latency:**
     - Every Skywings request now goes from Vercel through ngrok to the laptop. Skywings' Memorith client gives up after about 800 ms on a ranking read and renders without Memorith, so a slow hop shows as unranked listings, not as an error. Event writes (VIEW, IDENTITY) get 3 s, a chat turn 20 s and an Ask answer 15 s: nothing waits for the writes, and the other two wait for a model.
     - Put the Vercel functions in the region nearest the laptop: Project Settings → Functions → Region, for example `fra1` in Europe instead of the default `iad1`.
   - **ngrok's free-plan browser warning** applies only to requests that look like they come from a browser. Server-side `fetch` from Node isn't affected. Checked 2026-12-10: a `node` user agent gets the API's answer, a Chrome user agent gets ngrok's HTML page. If a request ever gets the HTML warning page, the client can send the header `ngrok-skip-browser-warning: 1`.
   - **When the laptop is off,** the site still renders, without memory: Skywings' client returns `null` on any failure instead of throwing. Keep the laptop awake and plugged in for the demo.
   - **Check:**
     - `curl https://gwenda-includible-untidily.ngrok-free.dev/health/ready` returns `Healthy`, and an unauthenticated `/v1` call returns 401 (both checked 2026-12-10; about 0.26 s round trip from the laptop through ngrok and back);
     - a page view on https://sitecore-memory-demo-nine.vercel.app appears in Admin's guest explorer as a VIEW for its browser id.
10. **Reset between rehearsals** (T4d.10): [`scripts/demo-reset.ps1`](../../scripts/demo-reset.ps1) erases the demo visitors through the erasure API (T5.1) and waits until every erasure has completed.
    - **The key:** the `demo-reset` key (scope `guests:erase` only), in `$env:MEMORITH_RESET_API_KEY`; without it the script prompts. Never pass it as an argument.
    - **Which visitors:**
      - `-AllGuests` takes every active, non-synthetic guest of the `travel` tenant. It reads them from the AppHost's Postgres container (found by the volume `memorith-postgres-data`), read-only, and erases each through the API by its browser id, or by a site login when it has none.
      - `-SeenSince <time>` keeps only the visitors seen since then, for example since the rehearsal started.
      - `-BrowserId <id>` and `-Identity email=<address>` (or `membershipId=<number>`) name visitors instead.
      - The personas (synthetic guests) are never erased. `-WhatIf` counts the visitors and erases nothing.

      ```powershell
      .\scripts\demo-reset.ps1 -AllGuests -WhatIf
      .\scripts\demo-reset.ps1 -AllGuests -SeenSince (Get-Date).AddHours(-2)
      ```
    - **What an erasure does:** it removes the visitor's memory, rankings and logins, including every device merged into them. In CDP it sends a `MEMORITH_TRAITS` event with every key empty to each of the visitor's browser ids, so Page builder conditions see nothing. The table the script prints gives each visitor's `cdp` outcome; `failed` means Memorith's data is gone but the traits were not cleared.
    - **What it can't do:**
      - **Delete the CDP profiles.** The embedded CDP has no API for that, so the profiles and their older events stay. Start every tab with SE Inspect's **New visitor**.
      - **Delete Page builder variants** that the act-6 agent created. Delete them by hand.
    - **The demo login:** sign in with a new email for each rehearsal. The `email` and `membershipId` identity rules would probably join the old CDP profile, with its affinities, to the new visitor (not tested).
    - **Exit code:** 1 if an erasure failed or was still pending after `-TimeoutSeconds` (default 120).

## Content changes on Skywings (T4d.2, in the Skywings repository)
Written to the serialized items on 2026-12-04, deployed and **published to Edge Live on 2026-12-09** (after a republish: see runbook step 3). This is what they contain.

- **On Edge Live:** 10 destinations under `Home/Destinations` and 48 linked hotel options under `Data/Hotels/{Destination}/` (4–6 per destination, none shared), plus the unlinked upstream option `Data/Hotels/Luxury Resorts` (runbook step 8).
- **Value formats:** Memorith reads `fields { name jsonValue }`, which gives checkboxes as `{ "value": true }`, numbers as `{ "value": 7.5 }` and multilists as arrays of linked items (`Seasons` with `fields.Title.value` = `winter`). The site's `field { value }` gives the raw strings instead: `"1"` / `""`, `"7.5"`, and `|`-separated ids.

- **Destination text:** `FlightTime` and `DirectFlights` describe departures from **DXB** (for example "About 7 hours direct from Dubai (DXB)"). They stay display text. `Price` is unchanged.
- **Destination template:** a new section **Trip Profile** on `DestinationPage`, with shared fields:
  - `DirectFromDXB`, `FamilyFriendly`, `Romantic` (checkboxes);
  - `FlightHoursFromDXB` (number);
  - `PriceFromUsd` (number, the amount in the `Price` text);
  - `Seasons` (multilist).
- **Seasons:** `Seasons` links the items under `/Data/Seasons` (Spring, Summer, Autumn, Winter; template `Custom Templates/Destination/Seasons/Season`). Each has a shared `Title` holding the lower-case value, so the Edge source (`LinkLabelField: Title`) gives `seasons: ["spring", "summer", ...]`.
- **Hotel template:** shared checkboxes `FamilyFriendly`, `AdultsOnly`, `VegetarianFriendly` and `KidsClub`, in the Hotel template's `Data` section. On the existing options: Luxury → vegetarian friendly; Mid-Range and Budget → family friendly; Boutique → none.
- **Hotel options for the acts:** every destination has two new options under `/Data/Hotels/{Destination}/`:
  - **Family Resorts** (family friendly, kids club, vegetarian friendly);
  - **Adults-Only Retreats** (adults only, vegetarian friendly).

  They are linked **last** in the destination's `Hotels` field, so the CMS order doesn't give the answer away.
- **Maldives:** a new destination page, which makes 10 destinations. It has:
  - four hotel options: Luxury Overwater Villas, Family Resorts, Adults-Only Retreats, Local Island Guesthouses;
  - activities, travel tips, weather and two highlights;
  - two photos in the media library (`skywings/Destinations/maldives-*`), CC0 from Wikimedia Commons.

  It replaces Vancouver in the home page's "Popular Destinations" (now Bali, Maldives, Barcelona, London), so act 1 can start on the home page.
- **Values,** tuned so that each act has one clear winner:

  | Destination | Direct from DXB | Hours | From USD | Seasons | Family | Romantic |
  |---|---|---|---|---|---|---|
  | Bali | yes | 9 | 799 | spring, summer, autumn | yes | yes |
  | Barcelona | yes | 7 | 1050 | spring, summer, autumn | yes | |
  | London | yes | 7.5 | 529 | spring, summer | | |
  | Maldives | yes | 4 | 1290 | winter, spring, summer | | yes |
  | New York | yes | 14 | 799 | spring, autumn | yes | |
  | Paris | yes | 7.5 | 799 | spring, autumn | | yes |
  | Phuket | yes | 6 | 799 | winter, spring | yes | |
  | Singapore | yes | 7.5 | 540 | winter, spring | yes | |
  | Tokyo | yes | 9.5 | 899 | spring, autumn | yes | |
  | Vancouver | no | 17 | 1140 | summer | yes | |

  - **Act 3** (family, layovers under 2 h, summer, visited Bali): once Bali is gone, **Barcelona** is the only direct, summer, family-friendly destination. London and the Maldives fly direct in summer but aren't family friendly; Vancouver is family friendly in summer but has no direct flight. On Barcelona's page, Family Resorts is the only option with a kids club and a vegetarian menu.
  - **Act 4** (just the two of us, anniversary): the **Maldives** is the only direct, romantic destination in summer (Paris is romantic, but in spring and autumn). On its page, Adults-Only Retreats is the only adults-only option.
- **Components:** the destination page shows a "Direct from DXB" badge in the flight card, and each hotel option shows tags from the new checkboxes (Kids club, Family friendly, Vegetarian menu, Adults only).
- **Deploy:** serialize the template and content changes (`Project.IndustryVerticals` for templates, `Project.Travel-Content` / `Project.Travel-Media` for content), deploy, and publish to Experience Edge.

## Site changes on Skywings (T4d.6, in the Skywings repository)
The Skywings repository tracks them as its own tasks (`docs/memorith/tasks.md` there): S1 the server-side Memorith client and event forwarding, S2 the ranked listings and "Why we suggest this", S3 the consultant chat, S4 the demo login, plus S5 and S6 below. As of 2026-12-11, S1, S3, S4, S5 and S6 are done and live on Vercel through the demo host (step 9); S2 is deployed, with acts 1 and 3 on Vercel still to run. What the site calls is summarized in [memorith-api.md](memorith-api.md), which the Skywings repository copies.

- The consultant chat widget, which goes through the head's server route to `POST /v1/assistant/{guestRef}/turns`.
- The destination listing and the home "selected destinations", ranked by `GET /v1/recommendations` (slot `home-destinations`); hotels on a destination page (slot `destination-hotels`, `context` = destination id).
- A CMS-based variant of the destination listing (for example `CmsList`), because the `Default` variant gets its cards only from search (SitecoreAI's embedded search since 2026-12-03), in search order. It renders the destinations from the CMS in CMS order, then reorders and hides them by Memorith; the search-based variant stays as it is.
- The "Why we suggest this" block, rendered from the explanation `key` / `text`. Every card shows its explanation. The keys and when each appears are in [memorith-api.md](memorith-api.md#explanation-keys).
- VIEW events forwarded with the item id.
- A demo login that sends IDENTITY to Cloud SDK and to Memorith. Built as **Join** (first name, email, password) and **Sign in** (email or membership number, password); no password is checked, stored or sent. Both identifiers go out: `email` as the SHA-256 of the trimmed, lower-cased address (the address never leaves the browser) and `membershipId`, an 8-digit number derived from that hash. The `email` and `membershipId` identity rules exist on the demo tenant (see above); send `street`, if at all, as a string.
- **S5, SE Inspect** (done 2026-12-09): a presenter panel beside the site, shown only with a flag and `?inspect=1`. It reads the visitor's embedded CDP profile through the `visitor_inspector` headless personalization and sends identity and custom events, including sample `MEMORITH_TRAITS` snapshots. **New visitor** gives the tab a fresh browser id, which is how a rehearsal starts a new visitor (T4d.10). Its Memory tab (S5c, done 2026-12-10) shows Memorith's facts for the browser id, through the memory API, and the newest `MEMORITH_TRAITS` snapshot through the `memorith_traits` headless personalization.
- **S6, Ask Skywings** (done 2026-12-11: on Vercel, in the popup and as a component on the home page): an **Ask** mode in the assistant popup (beside the consultant) and a page component `ask-skywings` that answer a visitor's question from the site's content, with numbered sources. Memorith answers over its catalog through `POST /v1/ask` (T4d.11, done 2026-12-10; scope `ask:write`, so the site needs a key created after that date); the site's `/api/memorith/ask` only forwards the question, with a 15 s timeout, a keyword-search fallback and 10 questions a minute per visitor. With the visitor's consent it also sends `guestRef`, so the question feeds memory.
