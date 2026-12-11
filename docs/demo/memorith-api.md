# Memorith API: what the Skywings site uses

This is a summary of the Memorith HTTP API from the Skywings site's point of view. The master copy is `docs/demo/memorith-api.md` in the Memorith repository; the Skywings repository keeps a copy in `docs/memorith/memorith-api.md`. The full contract is in Memorith's `docs/architecture/solution-architecture.md` (§5.3, §6.3 and §9) and in the API's OpenAPI document (`/openapi/v1.json`). If this file and Memorith disagree, Memorith wins; update this file.

Status legend: ✅ implemented in Memorith · 🕒 planned (Memorith task id). Last updated 2026-12-11.

## Basics
- **Base URL:** `MEMORITH_API_URL`, for example the `api` resource URL that Memorith's Aspire AppHost prints locally (`http://localhost:5125`). On Vercel it is the demo host, **`https://gwenda-includible-untidily.ngrok-free.dev`**: the presenter's local stack behind an ngrok tunnel on a static domain (Memorith's demo runbook, step 9). It only answers while that laptop runs the stack and the tunnel.
- **Auth:** an API key per client, sent as `X-Api-Key: mk_...` (or `Authorization: Bearer mk_...`). The key decides the tenant (`travel`).
  - Create one in the Memorith repository: `dotnet run --project src/Memorith.Workers -- create-api-key --tenant travel --name skywings` (needs `ConnectionStrings__memorith`; creates the tenant if it's new). The key is printed once.
  - **The key is server-side only:** keep it in `MEMORITH_API_KEY`, never with a `NEXT_PUBLIC_` prefix, and call Memorith only from Next.js API routes, `getServerSideProps` / `getStaticProps`, or middleware.
- **Local run with the travel tenant:** in the Memorith repository, `dotnet run --project src/Memorith.AppHost -- --Settings "samples/verticals/travel/appsettings.travel.json;samples/verticals/travel/catalog.edge.settings.json"`. The second file loads the catalog from Skywings' Experience Edge Live (it needs `Catalog:Edge:ContextId` in the AppHost's user-secrets); leave it out to run on Memorith's synthetic travel fixture.
- **Scopes:** `events:write`, `memory:read`, `memory:write`, `recommendations:read`, `assistant:write`, `ask:write`. A new key gets all of them by default. **A key keeps the scopes it was created with:** a key made before 2026-12-10 (such as `skywings-vercel`) lacks `ask:write`, so create a new key for Ask. Planned: `insights:read` (🕒 T4d.9).
- **Errors:**
  - 401: wrong or revoked key;
  - 403: missing scope;
  - 429: rate limited;
  - 400: invalid body (the whole batch is rejected).
- **Guest reference:** `guestRef` plus `guestRefKind`, which is `browser_id` (the default), `cdp_guest_ref`, or one of the tenant's identity providers: for the Skywings tenant `email` or `membershipId` (configured in Memorith, not fixed in code). Skywings uses the **Cloud SDK browser id**: in the browser `getBrowserId()` from `@sitecore-cloudsdk/core/browser` (Cloud SDK 0.5.8; it returns an empty string until the SDK has created its cookie), on the server the cookie `sc_<Live context id>`. Read it when sending, never cache it: on a first visit the personalize middleware can replace the id that Cloud SDK created, so a first view may land on another id. A `guestRef` that looks like an email address is rejected, except with `guestRefKind=email` (Memorith hashes it before the lookup). **An email may also be sent already hashed**, as `guestRef` or as an `email` identifier: the SHA-256 of the trimmed, lower-cased address as 64 hex digits (any case). Memorith keeps such a value as it is instead of hashing it again, so it matches a guest that Memorith hashed from the plain address.
- **Item ids:** Memorith's catalog ids are Sitecore item ids as **lower-case GUIDs with dashes** (the Content SDK's route item id), for example the Maldives page `511d9bea-3d93-5cfa-96f3-f466018eb425`. Send the same form in `data.sku` and `context`.

## ✅ `POST /v1/events`: forward behaviour and chat text
Send one event or an array of them (at most 100 per request, 1 MB in total). Scope `events:write`.

```json
{
  "eventId": "8f1c…",                 // unique per tenant: the idempotency key (at most 256 characters)
  "kind": "VIEW",                     // VIEW | ADD | CHECKOUT | SEARCH | IDENTITY | ORDER | CHAT | REVIEW, or a travel alias
  "guestRef": "<cloud sdk browser id>",
  "guestRefKind": "browser_id",
  "occurredAt": "2026-12-09T10:00:00Z",
  "sessionId": "optional",
  "text": "required for CHAT and REVIEW",
  "identifiers": [                    // usually on IDENTITY (the demo login): Cloud SDK's identifiers shape
    { "provider": "email", "id": "anna@example.com" },   // stored only as its SHA-256; or send that SHA-256 (hex) yourself
    { "provider": "membershipId", "id": "SW-1042" }
  ],
  "email": "shorthand for { provider: email, id }",
  "data": { "sku": "<destination or hotel option item id>", "category": "Beach" },
  "consent": { "personalization": true }
}
```

- **The viewed item:** VIEW events carry the item's Sitecore id in `data.sku` (or `data.productId`), the same id Memorith's catalog uses (Experience Edge source, T4d.3). That id is what links behaviour to the item.
- **Event kinds** are strings, matched ignoring case. The travel pack also accepts `BOOKING` and `ORDER_CHECKOUT` (→ ORDER) and `CONFIRM` (→ CHECKOUT). Any other kind rejects the request.
- **Identities:** `identifiers` link the visitor to Skywings' identity providers, `email` and `membershipId` (the same names as the SitecoreAI identity rules). An identity that another guest already holds merges the two guests: a login on a second device brings that device's visitor into the known guest. An unknown provider rejects the request.
- **Consent:** without `consent.personalization: true`, the event is dropped (until a real consent source exists).
- **Response:** 202, with one outcome per event: `accepted`, `duplicate` or `dropped` (`no_consent`, `guest_erased`).
- **Chat turns** don't need this endpoint: the assistant endpoint below stores them.

## ✅ `GET /v1/recommendations/{guestRef}`: ranked items
`?slot=<slot>&limit=1..10&context=<item id>&guestRefKind=browser_id`. Scope `recommendations:read`, rate limited per API key.

```json
{
  "slot": "home-destinations",
  "source": "cache",                  // cache | computed | popular
  "degraded": false,
  "items": [
    {
      "rank": 1, "sku": "<item id>", "itemId": "<item id>", "kind": "destination",
      "name": "Barcelona", "url": "/Destinations/Barcelona", "image": "…",
      "price": 1050, "salePrice": null, "currency": null, "score": 0.83,
      "explanation": { "key": "reason.rule", "args": { "label": "Direct flight from DXB" }, "text": "Direct flight from DXB" }
    }
  ]
}
```

- **Unknown guests:** an unknown or new guest gets popular items (`source: popular`), still 200.
- **Failures:** on 503 or a timeout, render the original CMS order. The page must never depend on Memorith being up.
- **Travel slots** (in `samples/verticals/travel/appsettings.travel.json`):
  - `home-destinations`: destinations only;
  - `destination-hotels`: the hotel options of the destination given in `context` (its item id);
  - `deals`: hotel options across destinations (a guess until the site maps its Deals to catalog items).
- **`itemId` and `kind`:** `itemId` is the same as `sku`; `kind` is `destination` or `hotel`.
- **Hotel options have no page of their own:** their `url` is the item path under `/Data/Hotels/...`. Link a hotel option to its destination's page.
- **"Why we suggest this":** render `explanation.text` (or localize by `explanation.key` and `args`) on **every card**. Every item carries exactly one explanation (decided 2026-12-09). The keys are defined below.

### Explanation keys
Each card's score is a sum of parts: similarity, browsing, fact rules, popularity, newness, business boosts. The explanation names the part that added the **most** to that card's score. The texts are the travel pack's (`src/Memorith.Infrastructure/Verticals/travel/pack.json`); a deployment can override them.

**From what the visitor said** (facts from the chat or an explicit fact):

| Key | Text | Shown when |
|---|---|---|
| `reason.family` | Great for families with kids | The visitor travels as a family, and the destination or hotel option is family friendly, or the hotel option has a kids club. |
| `reason.vegetarian` | Vegetarian-friendly menu | Someone in the party is vegetarian or vegan, and the hotel option has a vegetarian menu. |
| `reason.season` | Best in {value} | The visitor said when they travel (for example summer), and that season is one of the destination's best seasons. |
| `reason.romantic` | Romantic, adults only | The trip is for an anniversary or a honeymoon **and** the visitor travels as a couple. The hotel option is adults only, or the destination is romantic. |
| `reason.preference` | Because you prefer {value} | The visitor stated a liking for a value of an item field, for example a continent. |
| `reason.direct` | Direct flight from DXB | Defined, but not shown today. The short-layover rule **hides** destinations without a direct flight instead of raising the ones with one, and only raising produces a reason. |
| `reason.rule` | {label} | A fact rule without its own text. Every travel rule has its own, so it isn't shown. |

**From browsing** (page views, no chat):

| Key | Text | Shown when |
|---|---|---|
| `reason.category` | Because you often look at {category} | The visitor viewed several items with this label (`Beach`, `City`, …). After act 1 it reads "Because you often look at Beach". |
| `reason.price_band` | Within your usual budget | The price falls in the range of the items the visitor viewed. |

**Generic** (no single fact or label to name):

| Key | Text | Shown when |
|---|---|---|
| `reason.similar` | Matches the trip you have in mind | The biggest part is **similarity in meaning**. Memorith writes the visitor's profile as text (what they told us, plus the labels they browse most) and turns it into a vector with an embedding model. It does the same for each item's name, label, country, continent, activities and description, and compares the two. The item reads like this visitor's profile as a whole, but no one stated fact or label explains it. |
| `reason.popular` | Popular with travellers right now | Many visitors view or book it. Every item gets this one when the list itself is the popular list (`source: popular`: an unknown or new visitor). |
| `reason.new` | New on our site | Memorith added the item to its catalog recently. Newness halves every 30 days and counts from Memorith's first sync, not the Sitecore publish date. |
| `reason.featured` | Featured | A business boost from configuration. The travel tenant sets none, so it isn't shown. |
| `reason.default` | Suggested for you | Nothing added to the score, or the item fills up a short popular list from the catalog. |

`reason.brand`, `reason.product`, `reason.attribute`, `reason.bought_together`, `reason.complements_order` and `reason.frequently_bought` exist for retail. They don't occur on the travel tenant: it has no brands, doesn't turn single viewed items into preferences, and gives co-purchase no weight.

## ✅ Memory API: `/v1/guests/{guestRef}/...`
- `GET .../facts?status=active&type=&offset=&limit=` (`memory:read`): the active facts, newest first. The site uses them sparingly (for example the chat's greeting, or SE Inspect's Memory tab, S5c). The demo's inspector is Memorith Admin.
- `POST .../facts` (`memory:write`): add an explicit fact, for example "remember I always fly from DXB".
- `DELETE .../facts/{factId}` (`memory:write`): "forget this". Returns 204.
- `POST .../search` (`memory:read`): semantic search over the guest's facts.
- An unknown guest returns 404 and is never created by these calls.

## ✅ `POST /v1/assistant/{guestRef}/turns`: consultant chat (T4d.5)
`?guestRefKind=browser_id`. Scope `assistant:write`, rate limited per API key.

- **Request:** `{ "turnId": "…", "sessionId": "…", "text": "…", "consent": { "personalization": true } }`. `turnId` is at most 240 characters, `text` at most 2,000.
- **Response** (200 once the request is valid): `{ "turnId": "…", "outcome": "answered", "reason": null, "reply": "…", "factsUsed": [ { "id", "type", "subject", "predicate", "value", "text" } ] }`.
  - `answered`: the reply comes from the model;
  - `fallback`: a fixed reply, with `reason` `budget_exceeded`, `invalid_output` or `ai_unavailable`;
  - `duplicate`: a repeated `turnId`; `reply` is null, so keep showing the reply you already have;
  - `dropped`: no consent (`no_consent`) or an erased guest (`guest_erased`); `reply` is null and nothing is stored.
- The visitor's text is stored as a CHAT signal, so facts appear without a separate `/v1/events` call (within about 10 s with the travel settings). The reply is never stored.
- The model sees the guest's facts and the new message, not the conversation history.

## ✅ `POST /v1/ask`: Ask Skywings (T4d.11)
For the site's S6. Scope `ask:write`, rate limited per API key.

- **Request:**
  ```json
  {
    "q": "Which destinations have direct flights from Dubai?",   // required, at most 500 characters
    "locale": "en",                                             // optional: the site's language (letters, digits, '-')
    "guestRef": "<browser id>",                                 // optional; with consent the question also feeds memory
    "guestRefKind": "browser_id",                               // optional, as on the other endpoints
    "questionId": "…",                                          // optional, at most 240 characters: a retry stores the question once
    "sessionId": "…",                                           // optional
    "consent": { "personalization": true }
  }
  ```
- **Response** (200 once the request is valid):
  ```json
  {
    "outcome": "answered",              // answered | fallback
    "reason": null,                     // fallback: budget_exceeded | ai_unavailable | invalid_output | no_catalog
    "answer": "Barcelona [1] and the Maldives [2] …",
    "covered": true,                    // false: the site doesn't cover it; null on a fallback
    "citations": [
      { "n": 1, "itemId": "<item id>", "kind": "destination", "title": "Barcelona", "url": "/Destinations/Barcelona", "snippet": "A city of art, sunshine, and Mediterranean rhythm." },
      { "n": 2, "itemId": "<hotel option id>", "kind": "hotel", "title": "Adults-Only Retreats (Maldives)", "url": "/Destinations/Maldives", "snippet": "…" }
    ],
    "stored": false                     // true when the question was stored for the guest
  }
  ```
  - The `[n]` markers in `answer` index `citations` (1-based). `answer` is plain text, at most about 100 words, in the question's language.
  - **Hotel options** are titled with their destination, "Adults-Only Retreats (Maldives)", and their `url` is the destination's page (they have none of their own).
  - **`covered: false`:** the catalog doesn't answer the question; `answer` says so, and `citations` are the closest items (up to three, possibly none).
  - **`fallback`:** show `answer` (a fixed apology) or the site's own keyword-search fallback. There are no citations.
- **Answers come only from Memorith's catalog** (the destinations and hotel options it syncs from Experience Edge), which fits whole in the prompt: there is no search step. A destination's Trip Profile fields, flight text, highlights, seasons, visa note and price are in it; the page body is not.
- **Stateless by default:** the question isn't stored or logged. Only with `guestRef` and `consent.personalization: true` is it also stored as a CHAT signal (`stored: true`), so Ask feeds memory. The answer doesn't use the visitor's facts.
- **Site side:** Skywings' `/api/memorith/ask` only forwards the question (S6). An answer takes a few seconds (one model call with the whole catalog), so keep the site's own timeout (about 15 s), its keyword-search fallback and its rate limit per browser id.
- **Answers are not cached** in Memorith; the site may cache them per question if it wants.

## ✅ `POST /v1/guests/{guestRef}/erase`: GDPR erasure (T5.1)
Not called by the site: the demo reset script (T4d.10) and a privacy process use it. It needs a key with the scope `guests:erase`, which site keys don't have (ask for it by name: `create-api-key ... --scope guests:erase`).
- `POST /v1/guests/{guestRef}/erase` (`guestRefKind` as on the Memory API) → **202** with `{ erasureId, status: "pending", cdp, requestedAt, completedAt, statusUrl }` and a `Location` header. A browser id that was merged into a logged-in guest erases that guest, and with it every device merged into it.
- From that moment the visitor's events are dropped (`guest_erased`), and memory and rankings no longer use the old guest. Poll `GET /v1/erasures/{erasureId}` until `status` is `completed` (usually a few seconds).
- `cdp` says what happened to the `memory*` traits: `cleared` (a `MEMORITH_TRAITS` event with every key empty went to each of the visitor's browser ids, so Page builder conditions see nothing), `nothing_synced`, `no_target`, `not_configured`, or `failed` (CDP kept failing; Memorith's data was erased anyway). The CDP profile itself and its older events stay: the embedded CDP has no API to delete it, so the demo reset starts every tab with SE Inspect's **New visitor** instead.
- Afterwards the browser id is unknown (404 on a second erase). The visitor's next event creates a new, empty guest.

## 🕒 Other planned endpoints
- `GET /v1/insights/segments` (T4d.9): aggregates only, used by the Memorith MCP server in act 6.

## ✅ CDP side (T4.2)
These don't come from the site. Memorith's CDP Sync Worker writes the traits `memoryTravelParty`, `memoryDiet`, `memorySeason`, `memoryMaxLayover`, `memoryOccasion` and `memoryLastMemoryUpdate` (camelCase, Memorith's ADR-0017) whenever a guest's memory changes. `memoryTravelParty` carries only the party type: `solo`, `couple`, `family` or `friends`.
- **On the demo's embedded CDP:** a `MEMORITH_TRAITS` custom event with the full snapshot in `ext`, sent through the Edge proxy for the visitor's latest browser id (Memorith's ADR-0018). A removed key is sent empty. A Page builder custom condition reads the newest one (T4d.8). The embedded CDP has no Guest REST API, so there are no guest data extensions.
- **Reading them back:** the headless personalization `memorith_traits` (on Skywings' Live) returns the latest snapshot; `visitor_inspector` shows that the event arrived, but not its values.
- **On a standalone CDP** (only the recorded video): guest data extensions through the Guest REST API.

The site doesn't call CDP for this; it only keeps sending Cloud SDK events as before. That's also why the guest must be the Cloud SDK browser id: Memorith's events have to land on the same CDP profile.
