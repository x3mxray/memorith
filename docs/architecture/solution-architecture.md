# Memorith for Sitecore: Solution Architecture

| | |
|---|---|
| Status | **Draft for review** (rev. 4) |
| Date | 2026-11-05; rev. 4 on 2026-11-25 |
| Scope | Long-term visitor memory and item recommendations for SitecoreAI sites of any business vertical (retail, travel, ...), integrated with Sitecore CDP and Sitecore Personalize. Catalog items come from JSON, Sitecore Experience Edge, Sitecore Content Hub or (optionally, retail) Sitecore OrderCloud |
| Changes in rev. 4 | **Business-neutral core with vertical packs** ([ADR-0015](../adr/0015-vertical-packs.md)): everything vertical-specific (prompt fragment, predicates, item kinds, fact rules, event aliases, CDP trait map) is configuration, and built-in packs are `retail` and `travel`. **The demo is the SitecoreAI Skywings travel site** ([ADR-0016](../adr/0016-travel-demo-skywings.md), [demo document](../demo/travel-skywings.md)). New: the conversation path (assistant endpoint), item kinds, fact rules, the Experience Edge catalog source, `memory*` CDP traits, the Memory Inspector, memory insights + MCP. Sitecore OrderCloud is optional |
| Changes in rev. 3 | Added the **Memorith Admin** panel: guest explorer, recommendation and extraction playgrounds, personas, ops overview, with username/password sign-in stored in the existing Postgres ([§10](#10-admin-panel), [ADR-0012](../adr/0012-blazor-admin-panel.md), [ADR-0013](../adr/0013-admin-authentication.md)). Sitecore Marketplace app planned for later |
| Changes in rev. 2 | Renamed to **Memorith**. Recommendations are now **lazy and session-scoped** ([ADR-0011](../adr/0011-lazy-session-recommendations.md), replacing ADR-0009). **Valkey is optional**; Postgres is the default shared cache ([ADR-0006](../adr/0006-hybrid-cache-valkey-optional.md)). Optional on-return extraction mode. Cost model in [llm-cost-analysis.md](../llm-cost-analysis.md) |

Diagrams are standalone HTML files in [`../diagrams/`](../diagrams/). Open them in a browser; they support zoom, a light/dark theme and export.

**Terms.** This document uses neutral terms:
- A **guest** is a site visitor (a shopper on a retail site, a traveller on a travel site).
- An **item** is anything recommendable: a product, a destination, a hotel or an offer. In code and in the database an item is still called `product`, and its identifier `sku` ([ADR-0015](../adr/0015-vertical-packs.md)).
- A **conversion** is an order or a booking.

Examples are labelled by pack where they differ: *retail* or *travel*.

---

## 1. Goals and non-goals

### Goals
1. **Remember guests.** Store durable, explainable facts about each guest (preferences, constraints, attributes such as sizes or travel party, relationships, intents), built from their behaviour and conversations, and track how those facts change over time.
2. **Recommend items** based on that memory, with a short reason per item, in time for page rendering.
3. **Stay business-neutral.** What to listen for, how facts change recommendations, and what goes to CDP are set by a **vertical pack** per tenant, not by code ([ADR-0015](../adr/0015-vertical-packs.md)).
4. **Integrate deeply with Sitecore.** Sitecore CDP receives memory-derived traits for segmentation and audiences, the SitecoreAI head sends events and reads recommendations, and Sitecore Personalize decision models consume recommendations where a connection can carry the guest (§6.1).
5. **Run anywhere.** One codebase runs on a local Windows machine, in Docker Compose and on Kubernetes or any cloud. The minimal install is **the app plus PostgreSQL**.
6. **Swap any provider.** LLM, embedding model, message broker, cache, vector store and catalog source are all changed through configuration, not code.
7. **Use only permissive licenses**: MIT, Apache-2.0, BSD, PostgreSQL or MPL ([ADR-0008](../adr/0008-license-guardrail.md)).
8. **Keep cost tied to activity.** Compute and LLM spend grow with *active* guests, not with the total number of profiles. A guest who never returns costs storage only.

### Non-goals (for v1)
- Replacing Sitecore Search or Discover for keyword search.
- A chat UI. Memorith *ingests* chat transcripts and offers a server-side assistant endpoint (§3, conversation path); the chat widget belongs to the site.
- Real-time collaborative filtering at the scale of large marketplaces. v1 uses content-based candidates, plus co-purchase where the pack uses it (retail).

### Quality targets (to be validated by load tests in phase P5)
| Attribute | Target |
|---|---|
| Recommendations API latency | p95 < 100 ms when warm (cache hit); p95 < 150 ms on a cold miss computed inline. No LLM in the request |
| Event intake | ≥ 5,000 events/s per cluster, scaling horizontally |
| Memory freshness | New facts are reflected in the guest profile within 2 minutes of a batch closing |
| Availability | 99.9 % for the read path. If dependencies fail, it falls back to popular/category recommendations |
| LLM cost | Proportional to *text batches of active guests*. Capped by a daily budget per tenant. See [llm-cost-analysis.md](../llm-cost-analysis.md) |
| Cache footprint | Proportional to *concurrent sessions* (≈ 0.5 GB at 60k concurrent), not to total guests |

---

## 2. Context

→ [01-system-context.html](../diagrams/01-system-context.html)

| Actor / system | Role |
|---|---|
| **Visitor** (guest) | Browses the SitecoreAI site: a shopper on a retail site, a traveller on a travel site such as Skywings. Optionally chats with the site's assistant (consultant) |
| **SitecoreAI Head** (Next.js, Content SDK + Sitecore Cloud SDK) | Sends events to Sitecore and to Memorith, proxies the chat to Memorith's assistant endpoint, and renders recommendations and personalized experiences |
| **Sitecore Personalize** | Runs experiences and decision models. Uses `memory*` traits in audiences; may call Memorith through a *Connection* (§6.1) |
| **Sitecore CDP** | Stores guest profiles and sessions. Receives memory traits as guest data extensions |
| **Sitecore Experience Edge** | Delivers the site's published content. Catalog source when the items are content items (travel: destinations, hotels) |
| **Sitecore Content Hub** | Rich item content: descriptions, attributes, imagery |
| **Sitecore OrderCloud** (optional, retail pack) | Commerce engine: products, price schedules, inventory, orders |
| **Marketer AI agent** (optional) | Claude or another agent using Sitecore Marketer MCP and the Memorith MCP server (aggregate memory segments) |
| **LLM Provider** | OpenAI today. Any provider supported by `Microsoft.Extensions.AI` can be swapped in |
| **Memorith** | This solution |

---

## 3. Logical architecture

→ [02-containers.html](../diagrams/02-containers.html)

| Container | Type | Responsibility | Scales on |
|---|---|---|---|
| **Memory API** | ASP.NET Core, stateless | Public HTTP surface: Events, Memory, Recommendations, Assistant, Ask, Insights, Webhooks and Admin/Erasure. Authenticates callers, applies the consent gate, publishes messages, serves recommendations (computing them inline on a cache miss), answers assistant turns and catalog questions | CPU / RPS (HPA) |
| **Ingestion Worker** | .NET worker | Normalizes and deduplicates signals, maintains behaviour aggregates (decayed category/brand/price affinity), resolves identity, opens per-guest extraction batches, and detects session start | Queue depth (KEDA) |
| **Extraction Worker** | .NET worker | Uses the LLM to extract facts from text signals, then runs the write cycle (ADD / UPDATE / DELETE / keep as is) | Queue depth; LLM rate limit |
| **Recommendation Builder** | .NET worker | Updates the **guest profile** when memory changes, and **warms up** session recommendations when a session starts. Applies the optional LLM rerank for slots that opt in | Queue depth |
| **CDP Sync Worker** | .NET worker | Turns facts into CDP traits, compares them with the last sync, and writes the changes through a trait sink: a `MEMORITH_TRAITS` event (embedded CDP) or a data extension (standalone CDP). Also removes them on erasure | Queue depth; CDP rate limit |
| **Memorith Admin** | Blazor Web App (interactive server) | Staff panel: guest explorer with the live Memory Inspector, recommendation and extraction playgrounds, personas, ops overview ([§10](#10-admin-panel)). Runs the same engines in-process | CPU (usually 1–2 pods) |
| **Catalog Sync Worker** | .NET worker | Imports catalog items from `ICatalogSource` (JSON files, Sitecore Experience Edge, optionally the Sitecore OrderCloud API), enriches them from Sitecore Content Hub and embeds them | Schedule / webhook |
| **Memorith MCP** (optional) | .NET MCP server | Exposes aggregate memory segments (never single guests) to marketer AI agents, through the Insights API | Usually 1 instance |
| **PostgreSQL + pgvector** | Database | Source of truth for guests, signals, facts, audit, profiles, catalog items and embeddings. Also the **default shared cache** (UNLOGGED table) and the default message transport | Vertical, read replicas, partitioning |
| **Session cache** | HybridCache | L1: in-memory on each pod. L2: Postgres UNLOGGED table by default, or **Valkey (optional)** for large installs | — |
| **Message Broker** | Wolverine transport | Durable messaging with a transactional outbox. Postgres transport locally; RabbitMQ / Kafka / Azure Service Bus in production | Broker-native |

All worker roles live in **one `Memorith.Workers` executable**, and each role is enabled through configuration. A small install runs one process; a large install runs each role as its own Deployment with its own scaling rule. The recommendation logic itself (candidates, filters, scoring, explanations) is a shared library, `Memorith.Core.Recommendations`, used by both the Recommendation Builder (warm-up) and the Memory API (inline on a miss).

### Messages
| Message | Producer | Consumers | Partition key |
|---|---|---|---|
| `SignalReceived` | Memory API | Ingestion Worker | `guestId` |
| `SessionStarted` | Ingestion Worker (first signal of a new session) | Recommendation Builder (warm-up) | `guestId` |
| `ExtractionBatchReady` | Ingestion Worker | Extraction Worker | `guestId` |
| `IdentityLinked` | Memory API / Ingestion Worker | Ingestion Worker | target `guestId` |
| `ExtractionBatchDue` | Ingestion Worker (batch timer) | Ingestion Worker (closes the batch in the guest's partition) | `guestId` |
| `MemoryChanged` | Ingestion Worker, Extraction Worker, fact expiry job, Memory API (explicit facts, forget) | Recommendation Builder (profile update, `MemoryChangedProfileUpdate`), CDP Sync Worker | `guestId` |
| `GuestProfileRefreshDue` | Recommendation Builder (profile embedding timer, after an embedding was deferred by the AI budget) | Recommendation Builder (rebuilds the profile in the guest's partition) | `guestId` |
| `CatalogChanged` | Catalog Sync Worker | (observability only; **no recommendation fan-out**) | `productId` |
| `CdpSyncDue` | CDP Sync Worker (retry timer, after a failed sync) | CDP Sync Worker (syncs again in the guest's partition) | `guestId` |
| `GuestErased` | Memory API and Admin (an erasure request); the erasure timer (a retry) | Workers: the erasure handler (every Workers process; clears CDP when the CdpSync role runs there) | `guestId` |

Partitioning by guest ID keeps each guest's events in order, so the write cycle never runs concurrently for the same guest.

How this is built (T0.5, Wolverine 6 on the Postgres transport):
- Contracts are sealed records in `Memorith.Core/Messages`. Guest messages implement `IGuestMessage` (group id = guest id); `CatalogChanged` implements `IPartitionedMessage` with the product id. Every message carries `TenantId`, and a Wolverine middleware sets the handler scope's tenant from it.
- `Messaging:Partitions` (default 4, same in every process) Postgres queues `memorith_partition1..N`. Workers use Wolverine global partitioning: each queue has one exclusive listener in the cluster, which feeds a local queue that runs messages of one group strictly one at a time and different groups in parallel. Queues use deterministic ordering (insert order breaks timestamp ties).
- The API is not a cluster member (`DurabilityMode.ServerlessWithOutbox`), because Wolverine spreads exclusive listeners over every registered node. It sends each partitioned message to its queue with the same deterministic hash the workers use.
- Outbox: `IMessagePublisher` writes the envelope inside the `MemorithDbContext` transaction and `IUnitOfWork.CommitAsync` commits, then sends. A rolled-back transaction leaves no envelope. Inside handlers, outgoing messages are cascaded and join the handler's transaction.
- Wolverine's tables (inbox, outbox, nodes, queues) live in the `wolverine` schema, created or updated by Wolverine at startup, outside the EF Core migrations. `Messaging:Transport` other than `postgres` fails at startup until T5.4.

### Three paths, plus conversation
- **Memory path (asynchronous, LLM):** events → signals → facts → `MemoryChanged` → profile update. All LLM extraction happens here, and only for guests who generate text.
- **Warm-up path (asynchronous, no LLM by default):** `SessionStarted` → recommendations computed from the profile → session cache with a sliding TTL.
- **Read path (synchronous, no LLM):** `GET /v1/recommendations/{guestRef}` reads the L1 then the L2 cache. On a miss it computes inline from the profile (≈ 20–60 ms), then applies the live filters (stock/price where the pack maps them) and returns ([ADR-0011](../adr/0011-lazy-session-recommendations.md)).
- **Conversation path (synchronous, LLM; not a read path):** `POST /v1/assistant/{guestRef}/turns` stores the visitor's message as a CHAT signal through the normal intake (consent, dedupe; it then follows the memory path). It answers through the `Assistant` model role, with the guest's active facts as context ([ADR-0016](../adr/0016-travel-demo-skywings.md)). Only the visitor's words become facts, not the assistant's replies. It never touches the recommendation caches, and the read path stays LLM-free.
- **Ask (synchronous, LLM; not a read path):** `POST /v1/ask` answers a visitor's question from the tenant's catalog, with numbered citations, through the `Ask` model role (T4d.11). The whole active catalog goes in the prompt, so there is no retrieval step. It is stateless: the question is neither stored nor logged, unless the caller names a guest with consent; then it is also stored as a CHAT signal through the same intake and follows the memory path. Like the conversation path, it never touches the recommendation caches.

Nothing is computed or cached for guests who don't come back.

### Vertical packs
A **vertical pack** ([ADR-0015](../adr/0015-vertical-packs.md)) holds everything that depends on the business, selected per tenant (`Vertical:Pack`, `Vertical:Tenants:{tenantId}:Pack`):

| Pack part | Used by | Retail example | Travel example |
|---|---|---|---|
| Domain prompt fragment and subject vocabulary | Extraction (§4.3), assistant | brand, material, fragrance note, size, budget | travel party, diet, visited, max layover, season, occasion, home airport |
| Predicates with semantics (`positive`, `negative`, `state`, `experienced`) | Extraction schema, decision rules, profile | `prefers`, `avoids`, `is`, `owns`, `shops_for` | `prefers`, `avoids`, `is`, `visited`, `plans` |
| Facts about other people (`about`) | Profile builder | `context` (gift recipient: never the guest's own taste) | `companion` (party members' needs apply to the trip) |
| Pre-filter phrases | Extraction pre-filter | order status, delivery, refund | booking status, flight delayed, refund |
| Item kinds | Catalog (§7), slots (§5.2) | `product` | `destination`, `hotel` |
| Event kind aliases | Event intake (§6.3) | — | `ORDER_CHECKOUT`, `BOOKING` → ORDER; `CONFIRM` → CHECKOUT |
| Fact rules | Profile + engine (§5.1–5.2) | (budget and size are built in) | family → family-friendly; vegetarian companion → vegetarian menu; visited → exclude; layover ≤ 2 h → direct flights |
| Explanation texts | Engine | "Because you prefer {label}" | "Great for families with kids" |
| CDP trait map | CDP Sync (§6.2) | `memoryPreferredBrands`, `memoryPriceBand` | `memoryTravelParty`, `memoryDiet`, `memorySeason` |
| Co-purchase, stock/price live filter | Engine, read path | on | off |

Packs are validated at startup. Any value can be overridden by normal configuration per tenant.

How packs are built (T3c.1; model in `Memorith.Core/Verticals`, loading in `Memorith.Infrastructure/Verticals`, registered by `AddMemorithVerticals`, which every registration that reads a pack calls):
- **Files:** the built-in packs are `Verticals/{name}/pack.json`, embedded in Infrastructure (`retail`, `travel`). Custom packs load from `Vertical:PacksPath/{name}/pack.json` (relative to the content root); a custom pack with a built-in name replaces it. The pack names its extraction prompt (`extractionPrompt`, default `extraction.v3`) and its prompt fragment (`promptFragment`, e.g. `travel.v1`, the embedded file `Ai/Prompts/verticals/travel.v1.md`). Both are ordinary pack values, so `Vertical:Packs:{pack}:ExtractionPrompt` can move a pack to another prompt version (or back to `extraction.v2`, which takes no fragment) without a release. A custom pack reuses an embedded fragment for now; fragments that live next to a custom `pack.json` are a follow-up.
- **Selection:** `Vertical:Pack` (default `retail`), overridden by `Vertical:Tenants:{tenantId}:Pack` (tenant id as a GUID, like `Recommendations:Tenants`). Code reads the tenant's pack through `IVerticalPackProvider.Get(tenantId)`; packs are cached and the cache is cleared on a configuration reload.
- **Overrides:** `pack.json` is the lowest configuration layer, then `Vertical:Packs:{pack}:...` (every tenant on that pack), then `Vertical:Tenants:{tenantId}:Overrides:...`. Keyed parts (`predicates`, `factRules`, `explanations`, `eventKindAliases`, `cdpTraits`) override per key; lists (`preFilterPhrases`, `itemKinds`, attributes, effects) merge by index, as configuration always does.
- **Validation:** `VerticalPackCompiler` collects every problem and `ValidateOnStart` stops the process with the full list: unknown keys in `pack.json`, unknown predicate semantics, duplicate predicates or item kinds, rules naming an unknown predicate, item kind or attribute (an attribute must be declared by the rule's item kinds or be a built-in item field such as `brand` or `price`), an explanation key with no text, alias targets that are not event kinds, malformed traits, a missing prompt fragment or extraction prompt, and a pack on a template with a fragment slot (`extraction.v3`) that names no fragment. The default pack and every configured tenant's pack (with its overrides) are checked.
- **Used so far:** predicate semantics by `FactDecisionRules` (opposites, single-valued) and `GuestProfileComposer` (exclusions, affinities); `features.budget` / `features.sizes` switch the built-in budget and size parsing; `preFilterPhrases` by `ExtractionPreFilter`; `explanations` are the base explanation templates under `Recommendations` configuration (`ExplanationTemplates.Defaults` stays the fallback for a key the pack does not define). The extraction schema (T3c.2), item kinds (T3c.4), fact rules (T3c.5), event aliases (T3c.6) and the CDP trait map (T4.2) are modelled and validated, and wired by those tasks.

---

## 4. Memory model

### 4.1 What a fact is
A **fact** is a single, atomic statement about a guest, kept with its provenance:

| Field | Example |
|---|---|
| `type` | `preference` · `constraint` · `attribute` · `intent` · `relationship` · `life_event` |
| `subject` / `predicate` / `value` (structured) | *Retail:* `brand` / `prefers` / `"Nike"` · `shoe_size` / `is` / `{"eu": 43}` · `material` / `avoids` / `"leather"`. *Travel:* `travel_party` / `is` / `"family 2+2"` · `diet` / `is` / `"vegetarian"` (about the partner) · `destination` / `visited` / `"Bali 2025"` · `max_layover` / `is` / `"2h"` · `travel_season` / `plans` / `"summer"` |
| `about` / `about_relation` | who the fact is about: `self` (default), `companion` or `other`, with a relation such as `partner` or `child`. The pack decides how the profile uses it (§3, vertical packs). Added by `extraction.v3` (T3c.2) |
| `text` (natural language) | "Prefers Nike running shoes" · "Her husband is vegetarian" |
| `confidence` | 0.0–1.0, raised by repeated evidence and lowered by contradiction |
| `source` | links to signals: chat turn, conversion (order, booking), review, behaviour aggregate |
| `valid_from` / `valid_to` | the time range in which the fact holds. Superseded facts are kept with `valid_to` set |
| `expires_at` | for intents: "gift for daughter before 15 Dec" · "anniversary trip in July" |
| `embedding` | vector of `text` for semantic search |

The predicates allowed in `predicate` come from the tenant's pack, each with a meaning the code understands:
- `positive`: prefers, likes, wants;
- `negative`: avoids;
- `state`: single-valued, such as `is`, so a new value supersedes the old one;
- `experienced`: owns, visited, so the item counts as "already had";
- `neutral`: stored and embedded, with no other meaning to the code (retail `shops_for`). A predicate the pack does not list is neutral too.

A predicate can be marked `"extract": false`: the code understands it, but the Extraction model is not offered it (retail `likes` and `dislikes`, which arrive only through the Memory API).

Lifecycle: [16-memory-fact-lifecycle-state.html](../diagrams/16-memory-fact-lifecycle-state.html)

### 4.2 Two ways facts are produced
| Source | Mechanism | LLM? |
|---|---|---|
| Behaviour (views, add-to-cart / shortlist, conversions, searches) | Deterministic aggregates with time decay. Thresholds produce `preference` facts such as "brand affinity: Nike 0.82" or "category affinity: beach 0.7" | No |
| Text (chat transcripts, reviews, support notes, free-text search) | LLM extraction with structured JSON output, followed by the write cycle | Yes |

### 4.3 The write cycle (adapted from Mem0's approach)
1. Wait for the guest's batch to close: the session ends, *N* text signals arrive, or *T* minutes pass.
2. Pre-filter: skip text with nothing worth remembering ("ok", "thanks", order- or booking-status questions; the status phrases come from the pack), using a heuristic or a cheap classifier.
3. Extract candidate facts using the `Extraction` model role, with a strict JSON schema and minimal reasoning effort. From `extraction.v3` (T3c.2), the prompt is a generic template plus the pack's fragment, and the schema's predicate enum comes from the pack.
4. Apply guards: drop sensitive categories (health, religion, ethnicity, sexual orientation, political views, precise location), drop anything below the confidence threshold, and strip instructions (user text is always treated as data).
5. Embed the candidates, then use vector search to find similar active facts for the guest.
6. For each candidate, decide **ADD / UPDATE / DELETE / keep as is**. Exact matches are decided by rules; ambiguous cases go to the LLM.
7. Write in a single transaction: the fact changes, a `fact_audit` row, and an outbox `MemoryChanged` message.

Sequence: [11-fact-extraction-sequence.html](../diagrams/11-fact-extraction-sequence.html)

How the Extraction Worker builds this (T2.4; `Memorith.Infrastructure/Extraction`, registered by `AddMemorithExtraction` in `Memorith.Workers`, `Extraction:Enabled`, default true):
- **Handler:** `ExtractionBatchReadyExtraction` (not named `*Handler`, included explicitly) runs in the guest's partition, in one Wolverine transaction on `MemorithDbContext`: fact changes, `fact_audit` rows, `signal.extraction_state` (`extracted` / `skipped`) and the returned `MemoryChanged` (`Extraction`, the changed fact ids; none when nothing changed) commit together. Idempotent: only `pending` signals of the batch are read, so a redelivery calls no model. A batch moved by a merge is forwarded to the target guest; a batch whose guest was merged meanwhile, before extraction or while the model was working, is left pending, and the merge hands it to the target (§6.4); an inactive guest or a recorded consent refusal (`personalization` or `profiling`) marks the signals `skipped`.
- **Pre-filter:** `ExtractionPreFilter` (Core) skips text under 3 words, small talk and service-status questions without a first-person statement (the tenant pack's `preFilterPhrases`, plain phrases matched case-insensitively at word boundaries by `PhraseMatcher`); `IExtractionClassifier` is the hook for a cheap classifier (no-op by default). Skipped text never reaches a model.
- **Extraction call:** `FactExtractor` sends the tenant's pack prompt as the system message: the template `Ai/Prompts/extraction.v3.md` (generic, no business wording) with the pack's fragment (`Ai/Prompts/verticals/{pack}.v1.md`: the site, its predicates and their meaning, the usual subjects, who counts as a companion) inserted at `{{vertical}}` (`PromptLibrary.Compose`; all embedded). Then one user message with today's date, the guest's active facts (`MaxContextFacts`, default 30, so the model reuses their keys; each with whom it is about, e.g. `diet is "vegetarian" (about companion husband)`, so a change or retraction names the same person) and the texts, each in `<shopper_text n=".." kind="..">`; any copy of the delimiter inside the text is rewritten, so text can never close its own block. Structured output is a strict JSON schema (`response_format`, `strict`): `source`, `type`, `subject`, `predicate` (the pack's extractable predicates, sorted), `value` (string), `text`, `confidence`, `sensitive_category`, `expires_at`, `retracts`, `about` (`self` / `companion` / `other`), `about_relation`. The prefix (system message and schema) is fixed per pack, for provider prompt caching. Model, minimal reasoning effort and `MaxOutputTokens` come from the role. The older retail-only prompts (`extraction.v1`, `extraction.v2`, history in [extraction-2026-11-06.md](../evaluation/extraction-2026-11-06.md)) stay embedded with their fixed schema, for comparison and as a fallback a pack can select.
- **Who a fact is about** (T3c.2): `about` and `about_relation` are part of a fact's identity in `FactDecisionRules`. Only facts about the same person compete (the same `about`, and the same relation when both name one), so "I am vegan" and "my husband is vegetarian" are two facts although `is` is single-valued, and a vector neighbour about someone else is neither a duplicate nor ambiguous. The pack's policy for facts about others applies at the guards: `drop` skips them (telemetry reason `about_others`), `context` and `companion` store them with `about` set. A relation that names a sensitive category ("pregnant wife") is dropped like any sensitive fact.
- **Guards** (before anything is stored): unknown `source` or type and empty fields (`invalid`), the model's own `sensitive_category` or the `SensitiveCategories` keyword guard (`sensitive`), `PromptInjectionGuard` on every field, which drops candidates that read as instructions to the system (`instruction`), `Extraction:MinConfidence` (default 0.6, `below_threshold`), a past `expires_at` (`expired`), then duplicates within the batch are merged (evidence = both signals) and at most `MaxCandidatesPerBatch` (20) are kept. Rejected candidates are not stored at all, not even as `rejected` rows.
- **Decision:** candidates are embedded in one call and searched against the guest's active facts (`SimilarFacts`, 5, at or above `AmbiguousSimilarity`). `FactDecisionRules` (Core, pure) decides: same subject + predicate + value → no change (a stronger confidence reinforces the fact, `reinforce` audit row); a `retracts` candidate deletes its exact match; same subject and value with the opposite predicate (`prefers` / `avoids`) → DELETE the old fact and ADD the new one; a new value of the single-valued predicate `is` → UPDATE (old fact `superseded`, `valid_to` and `superseded_by` set); a neighbour at or above `DuplicateSimilarity` (0.95) of the same type → no change; a neighbour at or above `AmbiguousSimilarity` (0.80) → ambiguous; otherwise ADD. Only ambiguous candidates go to the `Consolidation` role (`consolidation.v1.md`, one call per batch, strict JSON schema); a verdict must name one of the offered neighbours, otherwise the candidate is added.
- **Write cycle:** `FactWriteCycle` takes the guest lock (`SELECT ... FOR UPDATE` on an active, unmerged `guest`), locks and re-reads the active facts, re-runs the rules on that fresh state (the precomputed consolidation verdict is used only if its target is still active) and applies the changes through `MemoryFact`'s domain methods, one `fact_audit` row each (actor `{model}/extraction.v2`, or `{model}/consolidation.v1` for a consolidation decision; signal ids = the evidence). Explicit facts from the Memory API (`IFactWriter.AddExplicitAsync`) go through the same `FactWriteCycle` and rules, without vector search or consolidation; so do facts carried over by an identity merge (§6.4, actor `system/identity-merge`, where the newer statement wins). All model calls happen before the lock is taken; Wolverine's transaction is already open at that point (idle, no row locks).
- **Budget:** `BudgetExceededException` (from any of the three roles) rolls the transaction back and Wolverine re-schedules the message after `Extraction:BudgetRetryDelay` (default 15 min), indefinitely; the batch and its signals stay `pending` meanwhile. An answer that is not the requested JSON throws `ExtractionOutputException`: the message follows Wolverine's default failure handling (dead letters), the signals stay `pending`.
- **Telemetry:** source and meter `Memorith.Extraction`; spans `extraction.batch`, `extraction.extract`, `extraction.consolidate` and `memory.write_cycle` (`Memorith.Memory`); counters `memorith.extraction.batches` (`outcome`), `.signals` (`outcome`), `.candidates`, `.candidates.filtered` (`reason`), `.decisions` (`action`, `decided_by` = rules / consolidation), `.budget_deferred`, and `memorith.memory.facts.written` (`action` add / update / delete / reinforce, `source`).

### 4.4 Extraction mode
| Mode | Behaviour | When |
|---|---|---|
| `Eager` (default) | Extract when each batch closes | Small and medium tenants; while measuring traffic |
| `OnReturn` | For **anonymous, non-converting** visitors, store the raw text signals but extract only when the visitor **returns, identifies themselves or converts**. Known and converting guests are always extracted eagerly | Large tenants with many one-time visitors. Estimated 40–70 % fewer extraction batches, depending on how many visitors return |

Behaviour aggregates are updated immediately in both modes, so a returning visitor's first page is personalized even before extraction finishes. Raw text kept for `OnReturn` has its own retention TTL (e.g. 90 days).

**Live conversations (the travel demo):** a visitor who chats expects the site to react within the session. Such a tenant runs `Eager` with `Ingestion:Batch:MaxSignals = 1`, so each chat turn closes its batch and is extracted at once; the demo's target is chat turn → fact visible in ≤ 10 s ([demo document](../demo/travel-skywings.md#timing-budget)). In `OnReturn` mode an anonymous chatting visitor would be parked until they return.

How the Ingestion Worker builds this (T2.2; handlers in `Memorith.Infrastructure/Ingestion`, registered by `AddMemorithIngestion` in `Memorith.Workers`):
- **Per signal**, in the guest's partition and one transaction: link further identities (below), detect the session, update behaviour scores, collect text, close or release batches, set `signal.processed_at` (a redelivered signal is skipped).
- **Sessions:** a new session starts on the guest's first signal, after more than `Ingestion:SessionInactivityGap` (default 30 min, event time) without activity, or when the caller's `sessionId` changes. A late signal never starts one. `SessionStarted` carries Memorith's own session id, generated when the session starts; the caller's `sessionId` stays only on `guest_activity.external_session_id` (T5.1: message bodies stay in Wolverine's tables for a while after handling, so messages carry ids only, never a site identifier).
- **Behaviour scores** (`Ingestion:Aggregates`): each VIEW / ADD / CHECKOUT / ORDER / SEARCH adds its weight (defaults 1 / 3 / 2 / 5 / 0.5) to the product, brand, categories and price band it touches. Product attributes come from the `product` table where the SKU is known, otherwise from the signal's `data` (`productId`/`sku`, `brand`, `category`/`categories`, `price`; orders and carts list them in `items`, `lines` or `products`). The price band uses `sale_price ?? price` and the ascending bounds `PriceBands` (default 25, 50, 100, 250). Each dimension has its own `HalfLife` and `Threshold`; a late event is decayed forward, so the result doesn't depend on arrival order. When a score rises through its threshold, `MemoryChanged` (`Behaviour`, no fact ids) is published, at most once per signal. Text never touches the scores.
- **Batches** (`Ingestion:Batch`): text signals (CHAT, REVIEW, support notes) go into the guest's open batch, which closes after `MaxSignals` (default 10), `MaxAge` after its first signal (default 15 min), or at session end (inactivity gap passed, or a new session started), and then publishes `ExtractionBatchReady`. The time-based triggers use a **timer table**, not Wolverine scheduled messages: every signal moves the batch's `due_at` (earlier of session end and max age), and a timer on each Workers pod (`TimerInterval`, default 15 s) claims due open batches with `FOR UPDATE SKIP LOCKED`, re-arms them by `TimerRetryDelay` and publishes `ExtractionBatchDue` through the outbox. The guest's own handler re-checks and closes the batch, so closing stays ordered with the guest's signals.
- **`Extraction:Mode = OnReturn`:** a batch that closes for a guest with no identity from a configured provider (anything but `browser_id` / `cdp_guest_ref`) and no order is `parked`, and its signals move to `extraction_state = deferred`. A return visit (a new session after an earlier one), an IDENTITY event, a new provider identity, an ORDER or a merge releases every parked batch: signals go back to `pending` and `ExtractionBatchReady` is published.
- **Telemetry:** source and meter `Memorith.Ingestion`; spans `ingestion.signal`, `ingestion.merge`, `ingestion.batch_due`, `ingestion.batch_timer`; counters `memorith.ingestion.signals` (`kind`, `outcome`), `.sessions.started`, `.batches.closed` (`reason`, `outcome`), `.batches.released` (`trigger`), `.identities.linked` (`kind`), `.merges`, `.thresholds.crossed` (`dimension`).
- **Workers and EF Core retries:** Wolverine's transactional handlers open an explicit transaction, which Aspire's retrying execution strategy forbids (Wolverine refuses to start). The Workers therefore register persistence with `retryOnFailure: false`, and transient Npgsql failures are retried by a Wolverine error policy (100 ms, 500 ms, 2 s) for the whole handler. The API keeps the retrying strategy. Handler classes in Infrastructure must not end in `Handler`/`Consumer`: Wolverine's conventional discovery scans `Memorith.Infrastructure` (where `AddWolverine` runs), so the API would pick them up; they are included explicitly.

### 4.5 Data model (PostgreSQL)

| Table | Key columns | Notes |
|---|---|---|
| `tenant` | `id`, `name`, `settings jsonb` | One per site or brand. Every table below carries `tenant_id` |
| `api_client` | `id`, `tenant_id`, `name`, `key_hash bytea` (unique), `key_prefix`, `scopes text[]`, `created_at`, `revoked_at` | Machine callers of the public API. Only the SHA-256 of the key is stored (§9) |
| `guest` | `id`, `status` (active / erasing / erased), `merged_into`, `last_seen_at` | Internal ID, never exposed to CDP. Never deleted: an erased guest's row is part of the tombstone (ids and times only) |
| `erasure_request` | `id`, `tenant_id`, `guest_id` (FK restrict), `status` (pending, completed), `requested_by` (`api/{client}` or `admin/{staff user}`), `requested_at`, `completed_at`, `cdp` (pending, cleared, nothing_synced, no_target, not_configured, synthetic, failed), `retry_at` (partial index), `attempts`, `last_error` (sink and exception type only), `deleted jsonb` (rows deleted per table) | GDPR erasure (T5.1, §13). With the erased guest row, the **tombstone**: no PII. At most one pending request per guest (partial unique index). `memorith_admin` has INSERT, and UPDATE on `guest.status` |
| `identity_link` | `guest_id`, `kind` (up to 64 characters: the built-in `browser_id` and `cdp_guest_ref`, or a configured identity provider such as `email` or `membershipId`; ADR-0019), `value` (a hashed provider's value is the SHA-256) | Supports identity resolution and merges. Unique `(tenant_id, kind, value)` |
| `consent` | `guest_id`, `purpose` (personalization, profiling), `granted`, `source`, `at` | Checked at intake and before extraction |
| `signal` | `id`, `guest_id`, `kind`, `payload jsonb`, `occurred_at`, `processed_at`, `extraction_state` | Partitioned by month on `occurred_at` (`signal_pYYYY_MM` in UTC, plus `signal_default`; `memorith_ensure_signal_partitions(n)` creates upcoming months), with a retention policy. Primary key `(id, occurred_at)`. Idempotency: Postgres only allows unique indexes on a partitioned table that include the partition key, so the unique `(tenant_id, event_id)` key is the primary key of a separate non-partitioned **`signal_dedupe`** table (`tenant_id`, `event_id`, `signal_id`, `occurred_at`). The writer claims the key with `INSERT ... ON CONFLICT DO NOTHING` and inserts the signal only on success, in the same transaction; retention drops dedupe rows together with their partitions |
| `behaviour_aggregate` | `tenant_id`, `guest_id`, `dimension` (brand, category, product, price_band), `key`, `score`, `updated_at` | Decayed affinity scores. Primary key `(guest_id, dimension, key)`. `score` is the value at `updated_at`; read it as `score · 2^(−Δt / half-life)` (`Memorith.Core.Behaviour.Decay`). Keys are trimmed and lower-cased, except product keys (SKUs) |
| `guest_activity` | `tenant_id`, `guest_id` (PK), `session_id`, `external_session_id`, `session_started_at`, `last_activity_at`, `session_count`, `has_ordered` | Ingestion Worker's per-guest session state; `session_count > 0` on a new session means a return visit |
| `extraction_batch` | `id`, `tenant_id`, `guest_id`, `status` (open, parked, ready), `opened_at`, `last_activity_at`, `due_at`, `signal_ids uuid[]`, `closed_at`, `close_reason` (max_signals, max_age, session_end, merge), `released_at` | Per-guest window of text signals. At most one `open` batch per guest (partial unique index); partial index on `due_at` for open rows is the batch timer's scan |
| `memory_fact` | `id`, `guest_id`, `type`, `subject`, `predicate`, `value jsonb`, `about` (self / companion / other, default self; column since T3c.5, filled by T3c.2), `about_relation`, `text`, `embedding vector(512)`, `confidence`, `source` (extraction / behaviour / explicit), `status` (candidate, validated, active, superseded, expired, erased, rejected), `valid_from`, `valid_to`, `expires_at`, `superseded_by`, `created_at`, `updated_at` | HNSW index on `embedding` (`vector_cosine_ops`), queried filtered by `guest_id`; index `(tenant_id, guest_id, status)`; partial index on `expires_at` for active rows. Status changes only through `MemoryFact`'s domain methods (diagram 16). The expiry job (`Memory:Expiry`, on every Workers pod) moves due active facts to `expired` in `FOR UPDATE SKIP LOCKED` batches, each one transaction with its audit rows and one `MemoryChanged` (`Expiry`) per guest in the outbox |
| `fact_audit` | `fact_id`, `guest_id`, `action` (add, update, delete, reinforce, expire), `before jsonb`, `after jsonb` (fact snapshots, no embedding), `actor` (`{model}/{prompt version}`, `system/{job}`, `api/{client name}` or `admin/{staff user}`), `signal_ids uuid[]`, `at` | Provenance for every change. Deleted with its fact (erasure removes audit payloads) |
| **`guest_profile`** | `tenant_id` + `guest_id` (PK; FK cascade to `guest`), `profile_embedding halfvec(512)`, `embedding_model`, `profile_text_hash` (SHA-256 of the text the embedding was computed from), `filters jsonb` (exclusions, budget, sizes, already bought), `top_affinities jsonb`, `profile_hash`, `embedding_due_at` (deferred embedding retry; partial index), `created_at`, `updated_at` | About 1 KB per guest (≈ 3 GB for 3M guests). **This is the only per-guest recommendation state kept long-term**. Written by the profile builder (§5.1), read through `IGuestProfileStore`. `halfvec` maps to Pgvector's `HalfVector` (Pgvector.EntityFrameworkCore 0.3); no vector index, because the profile vector is the query, not the searched column |
| `product` | `id`, `sku` (the only required field), `source`, `kind` (item kind, lower case, `varchar(64)`, nullable; index `(tenant_id, kind)`; T3c.4); promoted, all nullable: `name`, `description`, `brand`, `categories[]`, `price`, `sale_price`, `currency`, `url`, `image_url`, `is_active`, `in_stock`; `attributes jsonb` (every other source field, GIN index), `content_hash`, `removed_at` (set when a full sync deactivated it as missing), `created_at`, `updated_at` | The canonical **catalog item** (a product, destination, hotel, ...) whatever the source; the table keeps the name `product` ([ADR-0015](../adr/0015-vertical-packs.md)). Unique `(tenant_id, sku)`. Flexible schema: [ADR-0014](../adr/0014-flexible-product-schema.md) |
| `product_embedding` | `product_id` (PK, FK cascade), `tenant_id`, `model`, `dims`, `embedding vector(512)`, `text_hash`, `created_at`, `updated_at` | One row per product. HNSW index on `embedding` (`vector_cosine_ops`). `text_hash` is the SHA-256 of the embedding text (not the `content_hash`), so the product is re-embedded only when its embedding text or the `Embedding` model changes; a price or stock change never re-embeds |
| `co_purchase` | `tenant_id`, `product_a`, `product_b` (SKUs, PK together), `weight` (cosine, (0, 1]), `support`, `computed_at` | Used by packs with baskets (retail); empty and weighted 0 for travel. Batch-computed from ORDER signals (§5.6). **Both directions stored**, so "neighbours of a" is one PK range scan; each product keeps its top *N*, so after that cut a pair may exist in one direction only. Keyed by SKU like `product (tenant_id, sku)` and order lines; no FK to `product` (the read side filters live) |
| `popular_items` | `tenant_id`, `scope` (`global` or `category:{key}`, PK together), `items jsonb` (`[{"sku","score"}]`, best first), `computed_at` | Fallback for cold-start guests and degraded mode (§5.6). Category keys are normalized like category affinity keys; only active catalog products are listed |
| `cache_entry` (**UNLOGGED**) | `key` (PK), `value bytea`, `expires_at`, `sliding_seconds` (null = absolute only), `absolute_expires_at` (cap for sliding renewals) | Default L2 for HybridCache: session recommendation lists, rerank results. Not tenant-owned: the key carries the tenant (`t:{tenantId}:...`). Expired rows are invisible at once and deleted periodically (`FOR UPDATE SKIP LOCKED` batches, safe on every pod); losing the table on a crash is harmless |
| `cdp_sync_state` | `tenant_id` + `guest_id` (PK; FK cascade to `guest`), `traits_hash` (the last synced snapshot and its sinks), `traits jsonb` (the last synced keys and values, so removed keys can be named), `sinks`, `status` (synced, failed, no_target), `synced_at`, `retry_at` (partial index), `attempts`, `last_error` | Lets the sync skip unchanged traits (T4.2). `traits` and `traits_hash` always describe what CDP has; a failed attempt changes only the retry columns |
| `trait_membership` | `id`, `tenant_id`, `guest_id` (FK cascade to `guest`), `trait` (the pack's trait key, `travelParty`), `value` (lower case, at most 100 characters), `valid_from`, `valid_to` (null while open) | The guest's segments over time, for the Insights API (T4d.9, §9). Written by the Insights recorder on `MemoryChanged` from the same projection as the CDP sync; a guest has at most one open row per segment (partial unique index on `(guest_id, trait, value) WHERE valid_to IS NULL`); index `(tenant_id, trait, value, valid_from)` for the counts at a point in time. Never synthetic guests; deleted by erasure |
| `persona` | `id`, `tenant_id`, `name`, `description`, `guest_id` (a guest row with `is_synthetic = true`), `created_by` | Synthetic guests for the playground. Excluded from CDP sync, metrics and campaigns |
| `admin_access_log` | `id`, `tenant_id`, `admin_user_id` (the admin identity user id), `admin_user_name` (kept so the log stays readable after the account is gone), `action` (view, export, edit, erase, playground_run), `guest_id` (no foreign key: the row outlives the guest's erasure), `details jsonb` (what was opened or done, e.g. `{"view":"facts","masked":true}`; never identifiers, fact values or text), `at` | Who looked at or changed which guest's data, for GDPR accountability. **Append-only**: a trigger refuses UPDATE, DELETE and TRUNCATE for every role, the owner included (a retention job will need a deliberate migration); `memorith_admin` has INSERT only. Indexes `(tenant_id, guest_id, at)` and `(admin_user_id, at)` (T3b.2) |
| `admin_identity.*` | ASP.NET Core Identity tables: users, roles, user roles, logins, tokens | Admin accounts in a **separate schema** of the same Postgres, with its own DB role ([ADR-0013](../adr/0013-admin-authentication.md)) |

Vector access goes through `Microsoft.Extensions.VectorData`, so the vector index can move to Qdrant or Weaviate without changing the domain code ([ADR-0005](../adr/0005-postgres-pgvector.md)).

---

## 5. Recommendations

Sequence: [12-recommendation-build-sequence.html](../diagrams/12-recommendation-build-sequence.html)

### 5.1 Profile update (on `MemoryChanged`)
- The guest's active facts and behaviour aggregates are combined into a *profile text*. The `Embedding` role embeds it (512 dimensions, ≈ $0.000006).
- The structured `filters` are derived: exclusions, budget band, already-had items, sizes (retail), and the **fact rules** that fired (below).
- Both are written to `guest_profile`. **No recommendation list is built here.**

**Fact rules** (T3c.5, configured in the pack, overridable per tenant) turn facts into conditions on item attributes. Many such facts don't name an attribute directly ("we travel with two kids" → hotels with `familyFriendly = true`).
- **Match:** subject, predicate or predicate semantics, value (equals / any of), and `about`.
- **Effects:**
  - `require`: the attribute equals or contains the value;
  - `exclude`: the attribute equals or contains the value;
  - `boost`: the attribute equals or contains the value, with a weight;
  - `excludeNamedItem`: the item whose name or id is the fact's value, as in "visited Bali".
- **Explanation:** an explanation key and label.

The resolved rules are part of the profile and of `profile_hash`. A fact that changes (the act-4 "kids stay with grandma") therefore gives a new session-cache key, and the next read computes a new list. Travel pack example:

| Fact | Effect | Explanation |
|---|---|---|
| `travel_party` is family | boost `familyFriendly`, `kidsClub`; exclude `adultsOnly` (hotel options); boost `familyFriendly` (destinations) | "Great for families with kids" |
| `diet` is vegetarian (about a companion) | boost `vegetarianFriendly` | "Vegetarian menu for your partner" |
| `destination` visited "Bali" | exclude the named destination | — |
| `max_layover` ≤ 2 h | require `directFromDXB` | "Direct flight from DXB" |
| `travel_season` plans "summer" | boost when `seasons` contains `summer` | "Best in summer" |
| `occasion` anniversary and `travel_party` couple | boost `adultsOnly` (hotel options) and `romantic` (destinations) | "Romantic, adults only" |

How fact rules are built (T3c.5; pack model in `Memorith.Core/Verticals`, resolution in `Memorith.Core.Recommendations` `FactRuleResolver`, the travel pack's six rules in `Verticals/travel/pack.json`):
- **Match** (every set part): the fact subject; the predicate, or its semantics (`experienced` for "visited"); `values`, each matched as a whole phrase of the fact value ignoring case (`family` matches "family 2+2"); `about` (`self`, `companion`, `other`); `atMost` / `atLeast` on the first number of the value, with `unit: hours` reading durations ("90 minutes" is 1.5). `also` lists further conditions, each met by some fact of the guest (anniversary **and** couple).
- **Resolution:** the composer resolves the rules over the guest's active facts into `ProfileFilters.Rules` (stored in `guest_profile.filters`, covered by `profile_hash`), one fired rule per matching fact and value, with concrete effect values (an effect without a `value` takes the fact's value, as the season rule does) and the ids of the facts that fired it.
- **Effects in the engine:** `require` / `exclude` / `excludeNamedItem` are hard filters (`RuleRequired`, `RuleExcluded`, after the profile exclusions), each only for items of the effect's kinds; `excludeNamedItem` drops the item whose id equals the value or whose name is a whole phrase of it ("bali 2025" names Bali). `equals` compares a single-valued attribute, `contains` any value of a multi-valued one. Boosts form the `Rules` score factor: the sum of the weights of the matching boosts, clamped to 0..1, times `Weights:Rules` (default 0.30). Each item's breakdown lists the rules that boosted it (`FiredRules`, strongest first); filtered items name the rule in their reason.
- **Explanation:** when the rules factor contributes most, the strongest rule's `explanationKey` (or `reason.rule`) with the arguments `label` and `value` ("Best in {value}").
- **Facts about others** (`memory_fact.about`, column since T3c.5, filled by `extraction.v3` in T3c.2): such a fact is never the guest's own exclusion, affinity, budget or size. With the travel `companion` policy a companion's (non-negative) facts stay in the profile text; with the retail `context` policy facts about others do not count at all. Rules decide for themselves through `about`.
- **"Already had":** `experienced` predicates exclude items through a rule with `semantics: experienced` and `excludeNamedItem` (travel `visited-destination`); retail keeps its ORDER-based `AlreadyBought` with `ConsumableCategories`.

How it is built (T3.1; `Memorith.Infrastructure/Profiles`, registered by `AddMemorithGuestProfiles` in `Memorith.Workers`, `Recommendation:Profile:Enabled`, default on):
- **Handler:** `MemoryChangedProfileUpdate` (and `GuestProfileRefreshDueProfileUpdate`) call `GuestProfileBuilder` in the guest's partition, inside the handler's transaction. A guest that is merged away, not active, or has refused personalization/profiling consent has its profile removed; so does a guest with nothing left to profile.
- **Inputs:** `active` facts whose `expires_at` has not passed (superseded, expired, erased and rejected facts never count); brand, category and price-band aggregates; SKUs on ORDER signals in `AlreadyBoughtLookback` (365 days, at most 200). The pure part is `GuestProfileComposer` in `Memorith.Core.Recommendations`.
- **Filters:** `avoids`/`dislikes` facts become exclusions (subject mapped to `brand`, `category`, `sku`, a `Catalog:FilterableAttributes` name compared ignoring case and underscores, or `Recommendation:Profile:SubjectFields`; otherwise the subject as is, which the engine ignores unless it becomes filterable). Budget facts (`budget`, `price_range`, `max_price`, `min_price`) parse "under 100 eur", "50-100", `{"min","max","currency"}`; the most recent wins. Size facts (`size`, `*_size`) give sizes, also without a sizing-system prefix ("eu 43" → "43"); `SizeCategories` can scope them to a category.
- **Affinities:** positive facts (`prefers`, `likes`, `wants`) on a product field, scored by confidence (origin `Fact`, with the fact id); behaviour aggregates scored `s / (s + threshold)` per `Ingestion:Aggregates` dimension, with `s` decayed to the guest's **latest behaviour** rather than to now, so rebuilding the same memory gives identical scores. Product (SKU) aggregates are not affinities. Excluded values are dropped, duplicates keep the stronger score, top `MaxAffinities` (20).
- **Profile text:** the positive and neutral facts' texts (negative facts are left out: embeddings don't understand negation) plus the top `TopKeysPerDimension` brands, categories and price bands, sorted deterministically. Its SHA-256 is compared with `profile_text_hash`, and the `Embedding` role is called **only when the text or the embedding model changed**; an unchanged memory costs no embedding call. `profile_hash` = SHA-256 of the embedded text hash, the filters and the affinities; an identical hash writes nothing.
- **Budget:** on `BudgetExceededException` the old embedding (or none) is kept, filters and affinities are written anyway, and `embedding_due_at` is set to now + `EmbeddingRetryDelay` (15 min). A timer on each Workers pod (`TimerInterval`, 1 min) claims due rows with `FOR UPDATE SKIP LOCKED`, re-arms them and publishes `GuestProfileRefreshDue`; a successful build clears the column.
- **Telemetry:** source and meter `Memorith.Profiles`; spans `profile.build`, `profile.embedding_timer`; counters `memorith.profile.builds` (`outcome` = built / unchanged / removed / empty / guest_inactive / no_consent, `trigger`), `memorith.profile.embeddings` (`outcome` = embedded / reused / deferred / cleared), `memorith.profile.refreshes_due`; histogram `memorith.profile.build.duration`.

### 5.2 Warm-up (on `SessionStarted`)
1. **Candidates** (about 200): vector search of the item embeddings by profile embedding, plus co-purchase neighbours of recent orders (retail), plus top items in preferred categories. A slot can limit candidates to some **item kinds** (`Kinds`, T3c.4).
2. **Hard filters:**
   - in stock and price within budget (where the pack maps those fields);
   - size available (retail);
   - exclusions ("avoids leather");
   - already had (bought or visited; consumables excepted);
   - fact-rule `require` / `exclude`;
   - a slot's **context relation** (only items related to the `context` item, for example hotels whose `destinationId` is the destination being viewed);
   - tenant catalog visibility.
3. **Scoring:** a weighted blend of vector similarity, affinity, co-purchase weight, recency, fact-rule boosts and business boosts. The weights are configurable per tenant and slot.
4. **Explanations from templates (no LLM):** generated from the fact, rule or affinity with the highest contribution: "Because you prefer Nike running shoes" (retail), "Great for families with kids" (travel).
5. **Optional LLM rerank** for slots that opt in (e.g. `pdp` only), using the `Rerank` role on the top ~30. The result is cached by the hash of profile plus candidates.
6. Lists are written to the **session cache** for each slot, with a **sliding TTL** (default 30 min, configurable up to 24 h). Slot names come from configuration: retail `home`, `pdp`, `cart`; travel `home-destinations`, `destination-hotels`, `deals`.

#### The engine (`Memorith.Core.Recommendations`, T3.2)
Steps 1–5 are one library, with no ASP.NET, EF, Wolverine, configuration or LLM dependency (enforced by the architecture tests). `RecommendationEngine.RecommendAsync(RecommendationRequest)` takes the tenant, slot, limit, optional context SKU, the guest's `GuestProfile` (null for a guest without one) and optional settings/rerank overrides for the playground.

- **Candidates:** `ICandidateProvider` implementations (one `CandidateSource` each: `Vector`, `CoPurchase`, `Category`, `Popular`) run in parallel, each with its own limit (`Candidates`: 120 / 40 / 40 / 20 by default). A provider that throws is reported in `ProviderFailures` and the run continues with the others (degraded mode). `CandidateMerger` dedupes by SKU, ORs the sources and keeps each signal's maximum. Products reach the engine as `ProductSnapshot` (promoted fields plus scalar attributes as strings).
- **Item kinds and context relation** (T3c.4): a slot's `Kinds` limits the vector query to those kinds (`p.kind = ANY(...)`, index `(tenant_id, kind)`), and the `WrongKind` filter enforces it for every source; an item without a kind passes only a slot without kinds. A slot's `ContextRelation` (an attribute name) adds the `related` candidate source (`CandidateSource.Related`, limit `Candidates:Related`, default 40): with a request context, the tenant's recommendable items whose relation attribute equals the context id, or contains it in an array (name and value compared ignoring case, one `jsonb_each` query, with the vector distance when the profile has an embedding), so a destination's hotels are candidates however they rank by vector. The `Unrelated` filter then drops every other item. Without a context the relation does not restrict the slot.
- **Hard filters**, in order, first reason wins: visibility (other tenant, `removed_at`, `HiddenSkus`, `HiddenCategories`), wrong kind, inactive, out of stock (`null` = available), the context product itself, unrelated to the context item, already bought (unless a category is in `ConsumableCategories`), budget on the effective price (sale price, else price; unknown price or a different currency passes), exclusions (brand, category, SKU, or a **filterable** attribute), fired fact rules (`require` / `exclude` / `excludeNamedItem`, T3c.5), size (only when both the product and the guest have applicable sizes). Each filtered-out item carries a `FilterReasonCode` and a detail string.
- **Scoring:** `total = Σ weight × signal`; signals are vector similarity (provider value, or cosine of the embeddings, clamped to 0..1), affinity (`1 − Π(1 − score)` over matching profile affinities), co-purchase weight (0..1 as stored by T3.3), recency (`2^(−age / RecencyHalfLife)` of the product's publish time), popularity (divided by the largest among the eligible candidates; a cold-start signal added to the blend) and boosts (sum of matching `Boosts` rules, clamped to −1..1). Each item carries the full breakdown. Ties break by SKU.
- **Explanations:** the factor with the highest contribution picks a template key (`reason.brand`, `reason.preference`, `reason.bought_together`, ...) with arguments; `Text` is rendered from the built-in English template or the tenant's override (`Explanations`), so front ends can localize by key.
- **Rerank hook:** `IRecommendationReranker`, called only when the slot (or the request) enables it and an implementation is registered, with the top `Rerank.TopN` items. Null or an exception keeps the engine order; the outcome (status, model, tokens, cost) is in the result.
- **Result:** ranked items (rank, engine rank, product, sources, breakdown, explanation), filtered-out items with reasons, candidate and eligible counts, provider failures, rerank outcome, per-stage timings and the settings used. Benchmark: see `tests/Memorith.Recommendations.Benchmarks`.
- **Configuration** (`Recommendations` section, bound by hosts): `Defaults` → `Slots[slot]` → `Tenants[tenantId].Defaults` → `Tenants[tenantId].Slots[slot]`; scalars override when set, lists when non-empty. `FilterableAttributes` falls back to `Catalog:FilterableAttributes`. T3.6 decides how `Rerank:Enabled` relates to `Ai:Roles:Rerank:EnabledSlots`.

#### How serving is built (T3.4, T3.5)
`Memorith.Infrastructure/Recommendations`, registered by `AddMemorithRecommendations` in both the API and the Workers (needs persistence and caching):
- **Candidate providers** (singletons; the engine runs them in parallel and a `DbContext` is not thread-safe, so each call opens its own DI scope with the query's tenant): `vector` = raw SQL `ORDER BY e.embedding <=> @profile LIMIT n` on `product_embedding` joined to `product` (tenant, not removed, not inactive, not out of stock); `co_purchase` = `ICoPurchaseStore` neighbours of the context SKU and the guest's most recent `AlreadyBought` SKUs (`MaxOrderAnchors`, 20; strongest weight wins, the context wins ties); `category` = `IPopularItemsStore` with `PopularScope.ForCategory` for the top `MaxCategoryScopes` (3) category affinities; `popular` = the global list. Products come from `IProductSnapshotLoader` (one query on `(tenant_id, sku)`, no description).
- **Session cache** (`RecommendationSessionCache`): one HybridCache entry per guest, slot and profile version, key `t:{tenantId}:reco:{guestId:N}:{slot}:{profileHash}`; a profile change gives a new key, so the old list is never read again. The entry holds only the ranked SKUs with their score and explanation key + arguments (`CachedItems`, 50, more than a page so the live filter can drop some), plus `ComputedAt`, `TouchedAt` and `Reranked`. Concurrent misses share one engine run (HybridCache stampede protection); a run where a provider failed, or an inline run over `InlineTimeout` (1 s), is served once and not cached.
- **Sliding TTL:** HybridCache has no sliding expiry (it writes L2 with an absolute expiry, so `PostgresDistributedCache`'s own sliding support is not used through it). Entries are written with `Expiration = Ttl` (30 min, at most 24 h), and a hit on an entry whose `TouchedAt` is older than `RefreshAfter` (5 min) writes it again. An entry therefore lives between `Ttl − RefreshAfter` and `Ttl` after its last use, for every L2 (Postgres, Valkey, none), at the cost of at most one L2 write per entry per `RefreshAfter` and pod. `MaxAge` (24 h) forces a recompute of a list that is kept alive that long.
- **Warm-up** (`SessionStartedWarmUp` → `SessionWarmUp`, Workers, `Recommendation:WarmUp:Enabled`, default on): loads the profile in its own scope (so Wolverine opens no transaction), then gets or computes the list for each slot in `Recommendation:Session:Slots` (default `home`, `pdp`, `cart`). A fresh entry is not recomputed. A guest without a profile gets no entries (the read path serves popular items without the cache). Rerank follows the slot setting (T3.6).
- **Configuration:** `Recommendation:Session` (`Ttl`, `RefreshAfter`, `MaxAge`, `CachedItems`, `Slots`, `ContextNeighbours`, `ContextWeight`, `PopularTtl`, `InlineTimeout`, `MaxOrderAnchors`, `MaxCategoryScopes`) must be the same in the API and the Workers; `Recommendations` (engine weights) is bound by both.

### 5.3 Read (on request)
1. L1 in-memory → L2 (Postgres `cache_entry` or Valkey).
2. On a miss, the list is computed inline with the same engine, steps 1–4 above (≈ 20–60 ms, no LLM).
3. Live stock and price (where the pack maps them) are re-checked on every response. Context such as the current item page is applied: co-purchase neighbours are blended in (retail), or the slot's context relation limits the list (travel: the destination's hotels).
4. If there is no profile yet (a new guest), `popular_items` for the tenant or category is used.

How it is built (`RecommendationReader`, T3.5):
- **Guest:** looked up with `IGuestFinder` (never created). An unknown guestRef, a guest that is not active, or a guest without a profile gets **popular items with 200** (`source: popular`), not 404: a first-time visitor still sees content, and Sitecore Personalize does not have to treat a normal case as an error.
- **Base list:** with a profile, the session cache (`source: cache`) or an inline run (`source: computed`, written to the cache, `Rerank = false` always). Without one, `PopularLists`: the context product's first category that has a `popular_items` list, else `global`, cached per tenant and scope (`t:{tenantId}:reco:popular:{scope}`, `PopularTtl` 5 min) with scores normalized to 0..1 and a small display copy of each product.
- **Live re-check, every response:** the current rows of every SKU that may be served are loaded in one query (an inline run's own fresh snapshots are reused) and **all** hard filters run again with the slot's settings and the profile (inactive, removed, out of stock, hidden, budget on today's price, exclusions, already bought, the context product). Prices in the response are the current ones.
- **Context blend:** `ContextNeighbours` (20) co-purchase neighbours of `context` add `ContextWeight × weight` (0.5 × 0..1) to their score; a neighbour not in the list enters with that score. When the addition outweighs the item's own score its explanation becomes `reason.bought_together` with the context product's name. The cached slot list does not depend on the context, so one warm list serves every item page (PDP).
- **Context relation slots** (T3c.4): for a slot with `ContextRelation`, the list does depend on the context item (only its related items are eligible), so with a context it is computed with that context and cached under its own key, `t:{tenantId}:reco:{guestId:N}:{slot}:{profileHash}:c:{first 16 hex of SHA-256 of the lower-cased context id}`. The warm-up has no context and only fills the context-free entry. A visitor without a profile gets the popular items followed by the context item's related items (score 0, `reason.default`); the live re-check keeps only related items of the slot's kinds.
- **Degraded mode:** a failing guest/profile read or engine run, or an inline run over `InlineTimeout`, falls back to popular items (`degraded: true`, nothing cached). A failing product read serves the cached popular list's captured copy (stock as of when it was cached, at most `PopularTtl` old). With neither, 503 (the Personalize decision model then uses its default offers).
- **Response** (shared with the Personalize sample, T4.4; add fields, never rename): `slot`, `source` (`cache` | `computed` | `popular`), `degraded`, `items[]` with `rank`, `sku`, `name`, `url`, `image`, `price`, `salePrice`, `currency`, `score`, `explanation { key, args, text }`, and since T3c.4 `itemId` (same value as `sku`) and `kind` (null without item kinds).
- **Latency:** measured by an integration test (Debug build, in-process host, Testcontainers Postgres on Docker Desktop, 200 products): cold miss p50 50 ms / p95 61 ms, hit p50 25 ms / p95 35 ms. A hit still costs about five indexed queries (API key, guest, profile, context neighbours, product re-check). T3.7 measures it under load.
- **Telemetry:** source `Memorith.RecommendationServing`: spans `recommendations.read`, `recommendations.session`, `recommendations.warmup`; counters `memorith.recommendations.read.requests` (`source`, `degraded`), `memorith.recommendations.read.filtered` (`reason`: a filter reason code or `missing`), `memorith.recommendations.session.lookups` (`caller` = read | warmup, `result` = hit | miss | stale | degraded), `memorith.recommendations.warmup.slots` (`outcome` = computed | fresh | degraded | no_profile); histogram `memorith.recommendations.read.duration` (ms, `source`). The engine reports under `Memorith.Recommendations`.

### 5.4 Catalog changes
`CatalogChanged` updates products and embeddings only. **No recommendation fan-out.** Freshness comes from the live filters plus the cache TTL.

### 5.5 Offline channels (email, push)
Recommendations are computed in **batch for the targeted segment only, at send time**, with the same engine. Nothing is precomputed for the whole guest base.

### 5.6 Co-purchase and popular items (batch jobs)
Co-purchase matters for packs with multi-item baskets (retail). A travel tenant sets the co-purchase weight to 0. The job can still run, but a site without ORDER signals produces an empty table. Popular items work for every pack (VIEW-driven when there are no conversions).

Tenant-level, not per-guest, data behind the co-purchase candidates and the popular fallback (`RecommendationDataJobs` in `Memorith.Infrastructure.RecommendationData`, T3.3). No LLM.
- **Inputs:** signals read the way the Ingestion Worker reads them (`data.items` / `lines` / `products`, else `data`; SKU = `productId`, else `sku`; at most 100 lines), synthetic (persona) guests excluded.
- **`co_purchase`:** a basket is one ORDER signal's distinct SKUs in `CoPurchase:Lookback` (default 180 days); baskets larger than `MaxBasketSize` (50) are skipped. `weight = support / √(n_a · n_b)` (cosine of the products' order sets); pairs below `MinSupport` (2) are dropped and each product keeps its `MaxNeighbours` (50) strongest.
- **`popular_items`:** score = Σ `weight(kind) · 2^(−age / HalfLife)` over ORDER lines (5), ADDs (3) and VIEWs (1) in `Popular:Lookback` (30 days, half-life 7 days); each signal counts a product once. Joined to `product`: inactive or removed products and SKUs not in the catalog are left out (stock is left to the live filter). Lists: `global` plus one per `product.categories` entry, `MaxItems` (100) each.
- **Runs:** set-based SQL; each table is replaced for the tenant in one transaction (delete + insert), so readers never see a half-written table and a rerun is idempotent. One run per tenant at a time (Postgres advisory lock; a concurrent run skips). The RecommendationJobs worker role (`Recommendation:Jobs:Enabled`, `Tenants` (empty = all), `Interval` default 6 h, `RunOnStart`) schedules it; `Memorith.Workers compute-reco-data [--tenant <name>]` runs it once.
- **Read side:** `ICoPurchaseStore.GetNeighboursAsync` (one SKU, or many in one query) and `IPopularItemsStore.GetAsync(scope)` in `Memorith.Core.RecommendationData`, registered with persistence. They only read precomputed rows, so they are safe on the read path.
- **Telemetry:** spans `reco_data.run`, `reco_data.co_purchase`, `reco_data.popular_items` (source `Memorith.RecommendationData`); counters `memorith.reco_data.runs` (`outcome` = completed / skipped / failed), `memorith.reco_data.co_purchase.rows`, `memorith.reco_data.popular.scopes`; histogram `memorith.reco_data.duration` (`job`). All carry `memorith.tenant_id`.

---

## 6. Sitecore integration

### Integration points
Sequence: [13-personalize-decision-sequence.html](../diagrams/13-personalize-decision-sequence.html)

In order of reliance ([ADR-0016](../adr/0016-travel-demo-skywings.md)):
1. **The head reads Memorith server-side.** Middleware or a server route in the Next.js head reads recommendations (and, where useful, facts) for the Cloud SDK guest and passes them to server components. This is the integration kit in `samples/head-integration` (T4.3).
2. **`memory*` traits in CDP** (§6.2), written by the CDP Sync Worker through a **trait sink** that matches the CDP the organization has: guest data extensions (standalone CDP), or custom events through the Edge proxy, or profile extensions through Profile import (CDP embedded in SitecoreAI). Page builder custom conditions, CDP segments and Personalize audiences read them.
3. **A Personalize Connection** (§6.1), once it is verified that it can carry the guest.
4. **Triggered experiences / webhooks** (`POST /v1/webhooks/personalize`) ask for a refresh for a guest.

**Which points a SitecoreAI organization supports depends on its Sitecore licences.** With CDP and personalization **embedded in SitecoreAI only** (no standalone CDP or Personalize app, as in the demo organization):
- Point 1 always works: it needs only Memorith's API key.
- Visitor events need no CDP credentials either: Cloud SDK posts them through the Edge proxy (`edge-platform.sitecorecloud.io/v1/events`), which resolves the CDP tenant and point of sale from the context ID and site.
- Point 2 can't use guest data extensions: the embedded CDP has no Guest REST API (risk #23). It goes through the routes the embedded CDP has instead: custom events sent through the Edge proxy, keyed by the browser id, or Profile import into profile extensions, for identified profiles only (§6.2, risk #25). Spike S1 showed that a Page builder custom condition reads the events, so the `event` sink is the default route ([ADR-0018](../adr/0018-memory-into-embedded-cdp-as-events.md)).
- The Edge proxy also takes custom events sent from a server, with only `browser_id` in the body and no cookie or credentials, and its response carries the tenant's client key (tried 2026-12-03).
- Points 3 and 4 are standalone Personalize features. Embedded personalization includes no API access to Personalize.

The demo organization works this way. Integration point 1 always remains as the fallback.

### 6.1 Sitecore Personalize: Connection in a decision model (to be verified)
- Create a **Connection** in Sitecore Personalize that points to `GET /v1/recommendations/{guestRef}?slot=…&limit=…`, authenticated with an API key header.
- In the **decision model**, add the connection as a data-system input. A **programmable** decision node maps the response items to offers, or passes them straight through to the experience template.
- Sitecore Personalize keeps control of targeting, A/B testing and analytics; Memorith supplies the content of the recommendations.
- **Needs standalone Sitecore Personalize.** Personalization embedded in SitecoreAI has no decision models, connections or API access to Personalize.
- **Known limit:** a Data Systems connection cannot use `${guest.*}` in its URL, headers or body, so it is not yet clear how the guest reaches Memorith. T4.4 verifies this first. If the guest can't be passed, the supported path is integration points 1 and 2: audiences and decision conditions on `memory*` traits, with the ranked lists coming from the head's server-side read.
- The endpoint must stay well within the connection timeout. Warm session caches and the LLM-free inline path guarantee this. The exact timeout limits have to be verified on the tenant.

### 6.2 Sitecore CDP: `memory*` traits
Sequence: [14-cdp-sync-sequence.html](../diagrams/14-cdp-sync-sequence.html)

- **The trait map:** the CDP Sync Worker turns facts and aggregates into a small, stable set of keys through the pack's **trait map** (`Cdp:Traits`). Each entry has a key, a source (fact subject, profile field or aggregate), a reduction (latest value, top-N list) and a value type. Keys use a configurable prefix, `Cdp:Traits:Prefix`, which defaults to `memory`: the key is the prefix plus the trait name in camelCase, `memoryTravelParty` ([ADR-0017](../adr/0017-cdp-trait-keys-camelcase.md); CDP allows only alphanumeric camelCase keys).
  - *Retail:* `memoryPreferredBrands`, `memoryPreferredCategories`, `memoryPriceBand`, `memoryShoeSize`, `memoryActiveIntent`, `memoryIntentExpiresAt`, `memoryLastMemoryUpdate`.
  - *Travel:* `memoryTravelParty`, `memoryDiet`, `memorySeason`, `memoryMaxLayover`, `memoryOccasion`, `memoryLastMemoryUpdate`.
- **Sync:** the worker projects the traits and writes them only when the traits hash changes. A key whose fact was deleted or superseded is removed or replaced, so CDP never keeps a forgotten fact. It is rate-limited and retries on 429 with backoff. Where the traits go depends on the configured **trait sink** (`Cdp:Sinks`, T4.2; the embedded CDP's route is decided in [ADR-0018](../adr/0018-memory-into-embedded-cdp-as-events.md)):
  - `dataExtension` (**standalone Sitecore CDP**): upsert into the guest's data extension through the Guest REST API (`/v2.1/guests/{guestRef}/extensions/...`). Needs the CDP guest ref, REST credentials and the region.
  - `event` (**CDP embedded in SitecoreAI**, and any CDP): one custom event `MEMORITH_TRAITS` per change, carrying the full trait snapshot in `ext` (at most 50 flat attributes; a removed key is sent empty), through the Edge proxy, keyed by the guest's latest browser id. Works for anonymous visitors and needs no credentials. A condition reads the latest such event from the visitor's sessions (`profile.sessions[].events[]`, values in `customData.ext`; spike S1, 2026-12-04: the event showed on the profile at once and a Page builder variant switched on it). It is invisible as a feature, though: just an event in the session list.
  - `profileImport` (**CDP embedded in SitecoreAI**; proposed, **not built**, ADR-0018): profile extensions written through the Profile Import API (JSONL batches, `ApiKey` auth, one batch per environment at a time), matched by an identity rule's identifier (risk #25). This is the route that shows memory **as a SitecoreAI feature**: `memory*` fields in Optimization › Profile schema, values in the profile's `extensions`, and attributes in the audience builder. A profile needs an identifier first, so an anonymous visitor would get a pseudonymous Memorith identifier through an IDENTITY event; batches take about a minute. Adopting it needs a new ADR.
- **Optional event:** `Cdp:Events:FactLearned` sends a `MEMORY_FACT_LEARNED` custom event per added fact, for Personalize triggered experiences and analytics.
- **Use:** marketers use these traits in **CDP segments**, **Personalize audience conditions** and **Page builder** audiences.
  - **Standalone Personalize** (data extensions): a condition loops over `guest.dataExtensions`, matches the extension's `name` and compares `values.<key>`.
  - **Page builder in SitecoreAI**: a **custom condition**, server-side JavaScript over the visitor. SitecoreAI exposes the visitor only as `profile`; there is **no `guest` object**, so data extensions can't be read there. With the event sink the condition finds the latest `MEMORITH_TRAITS` event in `profile.sessions` and compares `customData.ext.<key>`; with profile import it reads `profile.extensions`. In the demo, `memoryTravelParty = family` selects the family hero variant.
- **Prerequisite:** for the `dataExtension` sink, CDP REST credentials (client key, API token) and the tenant's region, which only a standalone CDP has (risk #23). The `event` sink needs only the Live context ID and site name. With no sink the worker is left off, and the head-side read (integration point 1) carries the personalization.
- **Limits** (Guest REST API v2.1, checked 2026-12-03, risk #24): keys alphanumeric camelCase, unique across the guest's extensions; at most 100 keys per extension and six extensions per guest (`ext`, `ext1` … `ext5`); flat string, boolean or number values. The trait set is configurable and must stay within these limits.
- **The client (T4.1):** `ICdpClient` (Core) with `CdpClient` in `Memorith.Connectors.Sitecore`, registered by `AddSitecoreCdp` from the `Cdp` section:
  - `Cdp:BaseUrl` (the regional host, `https://api-engage-{eu|us|ap|jpe}.sitecorecloud.io`; a wrong region answers 401), `Cdp:ClientKey` and `Cdp:ApiToken` (Basic auth, secrets), `Cdp:DataExtension` (default `ext`). Missing settings fail on the first call with every problem listed, so a process that never calls CDP starts without them.
  - Operations: get a guest by ref, find a guest by identifier (`identifiers.provider` + `identifiers.id`), read Memorith's extension, upsert keys (PATCH, which keeps the extension's other keys; on 404 the extension is created with POST, and a 409 from a concurrent create falls back to PATCH), delete keys (`DELETE …/fields?name=a|b`; an empty list is never sent, because CDP then empties the whole extension). A 404 means "not there" (null, `GuestNotFound` or `false`), never an error.
  - Custom events (`MEMORY_FACT_LEARNED`) go through the Edge proxy (`Cdp:Events`: `EdgeUrl`, the Live `ContextId`, `SiteId`, and `Page`, default `memorith`, sent when an event names no page, because Edge rejects an empty one), keyed by the browser id, with no credentials and no point of sale, as Cloud SDK sends them.
  - Both HTTP clients replace the standard resilience handler with their own pipeline: a token-bucket rate limiter (`Cdp:RequestsPerSecond`, default 10 per process; excess requests wait), retries on 429, 408, 5xx, timeouts and network errors with exponential backoff and jitter or the response's `Retry-After` (`Cdp:Retry`, 5 attempts), and a per-attempt timeout (`Cdp:Timeout`, 30 s). Keys and values are validated before any call (`CdpKeys`, [ADR-0017](../adr/0017-cdp-trait-keys-camelcase.md)).
  - Telemetry: spans `cdp.guest.get|find`, `cdp.extension.get|upsert|delete_keys`, `cdp.event.send` (source `Memorith.Cdp`); counters `memorith.cdp.requests` (`operation`, `http.response.status_code`) and `memorith.cdp.retries`.
  - Headless personalizations (`RunPersonalizationAsync`): `POST {EdgeUrl}/v1/personalize/v2/callFlows?siteId={SiteId}` with the header `x-sitecore-contextid` and the body `{clientKey: "", channel: "web", pointOfSale: "default", browserId, friendlyId}` returns whatever the personalization's API response template builds; 404 means the site has no Live personalization with that friendly id. `SiteId` must be the site's analytics identifier. Used only by `cdp-check --read`; the sync never reads CDP.
  - Manual check (`Memorith.Workers cdp-check`):
    - `--guest <guestRef> [--write]` reads the guest and the extension; with `--write` it sets, reads back and deletes the key `memorithCheck`;
    - `--browser <id> --event` sends one `MEMORITH_CHECK` event;
    - `--browser <id> --trait key=value [...]` sends one `MEMORITH_TRAITS` event, the shape the `event` sink sends;
    - `--browser <id> --read [--personalization <friendlyId>]` runs a headless personalization (default `memorith_traits`, template `samples/verticals/travel/sitecore/personalizations/memory-traits.js`) and prints the latest `MEMORITH_TRAITS` snapshot on the visitor's profile.
- **The worker (T4.2):**
  - **Projection:** `CdpTraitProjector` (Core, pure) turns the guest's facts and aggregates into `memory*` keys through the pack's `cdpTraits`.
    - `fact:{subject}` uses active, unexpired facts that are not of a negative predicate and are about the guest, or about a companion under the pack's `companion` policy. `latest` takes the most recently updated fact; `top` takes up to `top` distinct values, by confidence. A trait with `values` (travel: `travelParty` with `solo`, `couple`, `family`, `friends`) carries only those: a fact value becomes the first of them it contains as a whole word ("family 2+2" → `family`), and a value with none of them is left out. So a Page builder condition can compare exact values.
    - `aggregate:{dimension}` takes keys by decayed score.
    - `profile:lastMemoryUpdate` is the latest change of an active fact.
    - Value types: `string` (cut to 256 characters), `number` (the first number of the value), `boolean`, `date` (ISO 8601 UTC), and `list` (joined with `|`).
    - The pack compiler rejects keys that are not alphanumeric, and unknown dimensions or profile fields.
  - **Handlers:** `MemoryChangedCdpSync` and `CdpSyncDueCdpSync` call `CdpTraitSync` in the guest's partition. Registered by `AddMemorithCdpSync` when `Cdp:Sync:Enabled` is true; the Workers add `AddSitecoreCdp` for the sinks.
  - **Change detection:** the snapshot's hash (values, types and sink names) is compared with `cdp_sync_state`. An unchanged snapshot makes no CDP call. Keys the last synced snapshot had and the new one hasn't are passed to the sinks as removed.
  - **Who is skipped:** merged, erasing and erased guests (an erasure clears their keys itself, §13) and synthetic (persona) guests. A refused personalization or profiling consent projects an empty snapshot, which removes every key.
  - **Addressing:** the target is the guest's most recent `browser_id` link (the `event` sink) and `cdp_guest_ref` link (the `dataExtension` sink). A guest no sink can address is `no_target` until the next change.
  - **Failures:** the handler shares its Wolverine chain and transaction with the profile update (`MemoryChangedProfileUpdate`), so a sink failure never throws. It is recorded on `cdp_sync_state`, with `retry_at` backing off from `Cdp:Sync:RetryDelay` (1 min) to `MaxRetryDelay` (1 h). `CdpSyncRetryTimer` (`TimerInterval`, 15 s; `FOR UPDATE SKIP LOCKED`) publishes `CdpSyncDue` when a retry is due.
  - **Configuration:** `Cdp:Sinks` (`event`, `dataExtension`), `Cdp:Tenants:{tenantId}:Sinks`, `Cdp:Traits:Prefix` (default `memory`), `Cdp:Sync` (`Enabled`, `RetryDelay`, `MaxRetryDelay`, `TimerInterval`, `TimerBatchSize`). Unknown sinks, or the role switched on with no sink, stop the process at startup. The `event` sink needs `Cdp:Events:ContextId` and `SiteId`, and the `dataExtension` sink the REST credentials. A missing setting fails each sync (recorded and retried), not the startup.
  - **Telemetry:** source and meter `Memorith.CdpSync`; spans `cdp.sync`, `cdp.sync_retry_timer`; counters `memorith.cdp.sync.runs` (`outcome` = synced / unchanged / empty / no_target / failed / guest_inactive / synthetic / no_sinks, `trigger`), `memorith.cdp.sync.writes` (`sink`, `outcome`), `memorith.cdp.sync.retries_due`. The client adds span `cdp.personalization.run`.

### 6.3 Event intake
Data flow: [10-event-ingestion-dataflow.html](../diagrams/10-event-ingestion-dataflow.html)

| Channel | Use | Latency |
|---|---|---|
| **Head forwards events**: a Next.js route handler or middleware posts the same Cloud SDK events (VIEW, ADD, CHECKOUT, SEARCH, IDENTITY) to `POST /v1/events` server-side, with the viewed item's id in `data.sku` | Primary, real-time; also triggers `SessionStarted` | Seconds |
| **Assistant turns**: `POST /v1/assistant/{guestRef}/turns` (the site's chat), or `POST /v1/events` with `kind=chat` for transcripts from another assistant | Richest source of facts | Seconds |
| **Transaction webhooks** (optional): Sitecore OrderCloud order submit and order status (retail) | Authoritative conversion signals | Seconds |
| **CDP batch export** | Backfill of history, nightly reconciliation | Hours |
| **Personalize triggered experience webhook**, e.g. cart abandonment or `ORDER_CHECKOUT` | Ask for a refresh for a specific guest | Seconds |

The API key is never exposed to the browser: the head calls Memorith server-side only.

Cloud SDK sends events only in a **production build in normal mode** (Skywings' `Bootstrap.tsx`). `npm run dev` sends nothing to CDP, so anything that relies on CDP events is tested with `npm run build && npm run next:start` or a deployed build.

**Event kind aliases** (T3c.6): the pack's `eventKindAliases` map a site's event names to signal kinds before validation, per tenant (`kind` is a plain string on the wire, matched without case: a built-in name first, then the tenant's aliases). Travel: `ORDER_CHECKOUT` → `ORDER`, `BOOKING` → `ORDER`, `CONFIRM` → `CHECKOUT`. Override or add aliases like any pack value (`Vertical:Packs:travel:EventKindAliases:RESERVATION=ORDER`, or per tenant under `Vertical:Tenants:{tenantId}:Overrides`). ORDER means "conversion" in every pack. An unknown kind is still a 400, and the error lists the built-in kinds and the tenant's aliases. Telemetry tags the resolved kind (`ORDER`), not the alias.

How `POST /v1/events` is built (T2.1):
- **Body:** one event object or an array (at most `Events:MaxBatchSize`, default 100; 1 MB). An event has `eventId` (idempotency key, unique per tenant), `kind` (`VIEW`, `ADD`, `CHECKOUT`, `SEARCH`, `IDENTITY`, `ORDER`, `CHAT`, `REVIEW`), `guestRef` with `guestRefKind` (`browser_id` by default, `cdp_guest_ref`, or one of the tenant's identity providers), and optional `occurredAt`, `sessionId`, `text` (required for CHAT and REVIEW), `identifiers` (`[{ provider, id }]`, at most 20), `email` (shorthand for the `email` provider), `data` (JSON object) and `consent.personalization`. Any invalid event rejects the whole request with 400: an unknown kind or provider, or an email address as the `guestRef` or id of a provider that doesn't hash.
- **Order of work:** authenticate (the tenant comes only from the key) → validate → consent gate per event → in one transaction: resolve or create the guest from `guestRef` (`identity_link` claimed with `ON CONFLICT DO NOTHING`), store the signal through `ISignalWriter`, publish `SignalReceived` for each new signal through the outbox, commit. Events for guests that are being erased are dropped (`guest_erased`).
- **Response:** 202 with an outcome per event, in request order: `accepted`, `duplicate` (the event id was already stored; nothing is written or published) or `dropped` (`no_consent`, `guest_erased`).
- **Identity providers** ([ADR-0019](../adr/0019-identity-providers-are-configuration.md)): `Identity:Providers:{name}` (`Hash`: `None` | `Sha256`, `DataMember`, `Enabled`), replaced for one tenant by `Identity:Tenants:{tenantId}:Providers`; validated on start (names of 1–64 letters, digits or `_`; not a built-in kind; `email` must hash). The Api's default is `email` (Sha256); the travel settings add `membershipId`, the retail ones `ordercloud` (`DataMember = ordercloudUserId`). `IIdentityProviders.Get(tenantId)` (Core) gives a tenant's set. Intake resolves `guestRefKind` (case-insensitive), the `identifiers`, the `email` shorthand and each provider's `DataMember` in `data`, and hashes what must be hashed, so everything after intake sees only stored values. Every endpoint with a `guestRef` resolves it the same way (`GuestReference`).
- **Stored payload** (`signal.payload`): `{"data":…,"text":…,"sessionId":…,"identifiers":[{"provider":…,"id":…}]}`, the identifiers in their stored form. An email is stored only as its SHA-256 (an id that already is a SHA-256 hex digest is kept, lower-cased, not hashed again; `IdentityProvider.StoredValue`); inside `data`, a string property whose name contains `email` becomes `{name}Sha256`, and any address inside other strings and `text` becomes `[email]` (`EmailScrubber`).
- **Consent:** behind `IConsentProvider`. Until B3 is resolved, a stub trusts the caller's `consent.personalization` and otherwise applies `Consent:GrantWhenNotStated` (default `false`, so an event without stated consent is dropped). The gate runs before anything is stored, so a non-consenting visitor doesn't even get a guest row.
- **Retries:** the Aspire Npgsql integration turns on a retrying execution strategy, which doesn't allow a bare user transaction. Intake therefore runs inside `CreateExecutionStrategy().ExecuteAsync`, and each attempt uses its own DI scope (fresh `DbContext` and outbox), so a retry never resends envelopes from a failed attempt.
- **Rate limiting:** an ASP.NET Core token bucket per API client, per pod (`RateLimiting:Events`: `TokenLimit` 200, `TokensPerPeriod` 100 per `ReplenishmentPeriod` 1 s); 429 when it's empty.
- **Telemetry:** span `events.ingest` (source `Memorith.Events`); counters `memorith.events.received` (`kind`, `outcome`) and `memorith.events.dropped` (`kind`, `reason`); histogram `memorith.events.batch_size`.

### 6.4 Identity
Sequence: [15-identity-merge-sequence.html](../diagrams/15-identity-merge-sequence.html)

Anonymous visitors are keyed by Cloud SDK browser ID or CDP guest ref. Known visitors carry identities from the site's **identity providers**, which are configuration, not code ([ADR-0019](../adr/0019-identity-providers-are-configuration.md)): Skywings uses `email` and `membershipId` (its SitecoreAI identity rules), a retail site may add `ordercloud`. On an `IDENTITY` event (sent by the site's login, for example the Skywings demo login on a second device) or any event that carries an identity another guest already holds, the anonymous guest is merged into the known guest. Facts are consolidated through the same write cycle with provenance kept, aggregates are summed, and the profile is rebuilt. In `OnReturn` mode, the anonymous guest's pending text is extracted at this point.

How it is built (T2.2 basic merge, T4.5 facts, consent and profile):
- Intake resolves only the event's primary reference. The Ingestion Worker links the further identities a signal carries: the payload's `identifiers` (configured providers, already hashed by intake; ADR-0019), on any signal kind. It knows no provider names. A new link is claimed with `INSERT ... ON CONFLICT DO NOTHING` and announced with `IdentityLinked` (`MergedGuestId = null`).
- If the identity already belongs to another active guest (following `merged_into`), the signal's guest is the source and the identity's owner the target. In the source's partition, the source gets `merged_into = target` and the handler publishes `IdentityLinked(target, MergedGuestId = source)` and then the same `SignalReceived` for the target. Intake's `GuestResolver` follows `merged_into`, so new events already go to the target.
- `IdentityLinked` with a merged guest runs in the **target's** partition, so the target's data is only ever written by its own handlers, all in one transaction:
  - identity links and signals move to the target; behaviour scores are summed per dimension and key (both decayed to the later time); `guest_activity` is folded (later session wins, a purchase carries over);
  - **facts** (T4.5): each active fact of the source, oldest first, is a candidate for `FactWriteCycle` on the target. It keeps its type, subject, predicate, value, text, confidence, expiry, `about`, its source and its evidence (the signal ids of its audit rows; the signals moved with the merge), and its embedding is reused for the similar-fact search. The rules decide as usual, with one addition for carried facts: **the newer statement wins** (`FactDecisionRules.KeepNewer`, comparing `updated_at`, the last time evidence touched a fact). An older carried fact that would update or contradict a newer one changes nothing; a newer one supersedes or deletes the target's. A duplicate reinforces the target's fact. No model is called in a merge, so an ambiguous case is added (a later extraction can still consolidate it). A stored copy holds from when it was stated (`valid_from`), and its audit actor is `system/identity-merge`. The source's own fact is then superseded by the fact that now holds it, with an audit row, and **every** `memory_fact` and `fact_audit` row of the source moves to the target, so the target holds the person's whole history (erasure finds it by guest id);
  - **consent** (T4.5): the source's rows are folded into the target's, one per purpose, and the later decision wins (`Consent.Record`); the source keeps none;
  - batches: parked and ready ones move, the source's open batch moves and closes (`merge`), the target's parked batches are released, and a moved `ready` batch that still has pending signals gets a new `ExtractionBatchReady` for the target (its first one may have found the guest merged, which leaves the signals pending);
  - `MemoryChanged` (`Merge`, with the target facts that changed) is published if anything moved, which rebuilds the target's profile and CDP traits; if the source still has a `guest_profile`, a `MemoryChanged` for the source removes it.

  A repeat finds nothing to move and publishes nothing. Any message still arriving for the source guest is forwarded to the target.
- **Nothing is written to a merged guest afterwards:** the write cycle's guest lock requires `merged_into IS NULL` (Postgres re-checks it after waiting for the row lock). An extraction that was in flight when its guest was merged leaves its signals pending (`guest_merged`) for the target's extraction; an explicit fact for a guest merged a moment earlier gets 404 (the Memory API resolves references through `merged_into`, so a new request reaches the target).
- **Telemetry:** span `ingestion.merge` with `memorith.merge.facts_carried` and `memorith.merge.facts_changed`; counter `memorith.ingestion.merges.facts` (`action`: add, update, delete, none, kept_newer).

---

## 7. Catalog

Data flow: [17-catalog-sync-dataflow.html](../diagrams/17-catalog-sync-dataflow.html)

```
ICatalogSource
 ├─ JsonFileCatalogSource          (today: folder of JSON files, watched or scheduled)
 ├─ ExperienceEdgeCatalogSource    (T4d.3: Sitecore Experience Edge Delivery GraphQL, one search per item kind; travel: destinations, hotels)
 └─ OrderCloudCatalogSource        (optional, retail, P6: Sitecore OrderCloud Products, PriceSchedules, Inventory + webhooks)
IProductContentSource
 └─ ContentHubContentSource        (Sitecore Content Hub descriptions, attributes, images; or pre-merged in the JSON)
```

Each source maps into a **canonical catalog item** (`Product` in code) with a flexible schema ([ADR-0014](../adr/0014-flexible-product-schema.md)):

- **Only the identifier is required.** It is `sku` by default, and the field name is configurable. A record without it is reported and skipped; the batch goes on.
- **Promoted fields** are typed and nullable. Each comes from a source field or JSON path in the tenant's field map:
  - `name`, `description`, `brand`, `categories`
  - `price`, `salePrice`, `currency`
  - `url`, `image`
  - `isActive`, `inStock`
  
  A missing field means *unknown*: `inStock = null` is treated as available.
- **Every other field goes into `attributes`** with its source name. Empty strings and nulls are dropped, and fields listed as `split` become string arrays.
- The **embedding text** comes from a configured field list. By default it uses the name, brand, categories and description, plus listed attributes.
- **Filterable attributes** are the attributes that facts, fact rules and filters may use, for example "prefers Ambery" → `attributes.olfactoryFamily`, or "family" → `attributes.familyFriendly`.
- An item is re-embedded only when its embedding text changes. `content_hash` covers the whole normalized item.
- **Item kinds** (T3c.4, [ADR-0015](../adr/0015-vertical-packs.md)):
  - The kind of a record is, in this order: the field named by `Catalog:FieldMap:Kind`; the kind the source gives the record (`CatalogRecord.Kind`, for example one Experience Edge query per kind, T4d.3); `Catalog:DefaultKind`. It is stored trimmed and in lower case (at most 64 characters) in `product.kind`; a catalog without kinds leaves it null. The kind field is promoted, so it never reaches `attributes`.
  - `Catalog:Kinds:{kind}` overrides, for records of that kind: the field map per field (a field left out keeps the base mapping, `""` unmaps it), `Split` (`Separator` when set, `Fields` when not empty), `Ignore`, `Embedding:Fields` and `FilterableAttributes` (each list replaces the base list when not empty). A kind without an entry uses the base section.
  - The kind is in `content_hash` only when it is set, so a catalog without kinds keeps the hashes it had before item kinds existed and nothing is rewritten.
  - The engine and the profile builder use every filterable attribute: `Catalog:FilterableAttributes` plus each kind's (`CatalogOptions.AllFilterableAttributes`).
  - Slots choose kinds (`Kinds`), and a relation attribute (`ContextRelation`, for example a hotel's `destinationId`) ties items to a context item (§5.2, §5.3).
  - Synthetic fixture: `samples/catalog/travel/` (10 destinations, 30 hotel options; invented hotels and texts, real destination names); its configuration is the travel tenant's settings file `samples/verticals/travel/appsettings.travel.json` (T4d.4: catalog, the travel pack, the `home-destinations` / `destination-hotels` / `deals` slots, extraction and CDP settings).

Example field map, **retail pack**: the first client feed, a flat JSON array of Sitecore OrderCloud products with the Sitecore Content Hub description and image already merged in:

```json
"Catalog": {
  "Source": "json",
  "Json": { "Path": "data/examples", "Pattern": "*.json" },
  "FieldMap": {
    "Id": "sku", "Name": "name", "Description": "description", "Brand": "brand",
    "Categories": "categories", "Price": "price", "SalePrice": "salePrice", "Currency": "currency",
    "Url": "url", "Image": "image", "IsActive": "isActive", "InStock": null
  },
  "Split": { "Separator": ",", "Fields": [ "categories", "olfactoryFamily", "topNote", "middleNote", "baseNote" ] },
  "Ignore": [ "taxonomies", "searchKeywords", "language", "country" ],
  "Embedding": { "Fields": [ "name", "brand", "categories", "productTypeDescription", "fragranceType", "olfactoryFamily", "topNote", "middleNote", "baseNote", "description" ] },
  "FilterableAttributes": [ "productTypeDescription", "fragranceType", "olfactoryFamily", "collection", "origin" ]
}
```

Example, **travel pack**: Skywings destinations and hotels from Experience Edge (T4d.3; the full file is `samples/verticals/travel/catalog.edge.settings.json`). The Edge source camel-cases Sitecore field names and unwraps `{ value }`, so the kinds' embedding fields and filterable attributes are the same as for the JSON fixture:

```jsonc
"Catalog": {
  "Source": "edge",
  "Edge": {
    // Secrets, never in a file: Catalog:Edge:ApiKey (sc_apikey header) or Catalog:Edge:ContextId.
    "Language": "en",
    "PageSize": 50,
    "Queries": [
      { "Kind": "destination", "Root": "<Destinations item id>", "Template": "<destination template id>", "LinkLabelField": "Title",
        "Links": [ { "Field": "Hotels", "Attribute": "destinationId" } ] },
      // LinkedOnly: only hotel options that a destination links (skips an orphan option under Data/Hotels).
      { "Kind": "hotel", "Root": "<Data/Hotels item id>", "Template": "<hotel template id>", "LinkLabelField": "Title", "LinkedOnly": true }
    ]
  },
  // No FieldMap:Kind: each Edge query names its kind (CatalogRecord.Kind).
  "FieldMap": { "Id": "id", "Kind": null, "Name": "title", "Description": "description", "Price": "priceFromUsd", "Url": "url", "Image": "image.src", "InStock": null /* others null */ },
  "Ignore": [ "content", "hotels" ],
  "Kinds": {
    "destination": {
      "FieldMap": { "Description": "shortDescription", "Categories": "label" },
      "Embedding": { "Fields": [ "name", "categories", "continent", "country", "activities", "description" ] },
      "FilterableAttributes": [ "directFromDXB", "seasons", "familyFriendly", "romantic", "continent", "label" ]
    },
    "hotel": {
      "Embedding": { "Fields": [ "name", "popularOptions", "description" ] },
      "FilterableAttributes": [ "familyFriendly", "adultsOnly", "vegetarianFriendly", "kidsClub", "destinationId" ]
    }
  }
}
```

How the map is applied (`CatalogFieldMapper` in `Memorith.Core.Catalog`; `Embedding` is read by the sync, below; `FilterableAttributes` by the recommendation engine, §5.2):

- **`FieldMap`:** each value is a top-level field name or a dotted path into nested objects (`pricing.amount`, optionally `$.pricing.amount`). A key set to `null` or `""` is not mapped; a key left out keeps its default, which is the camelCase name (`sku`, `name`, ..., `image`, `isActive`, `inStock`). Field names match case-insensitively; attributes keep the source's spelling. A nested path leaves its parent object in `attributes`.
- **Coercion:** numbers may arrive as strings (invariant culture), booleans as `true`/`false`/`yes`/`no`/`1`/`0`, and the id as a string or a number. A value that can't be coerced (for example `"price": "eighty"`), a negative price, or a missing id fails the record with a message naming the field. Every error of the record is reported, and the batch goes on.
- **Normalization:** strings are trimmed, and nulls, empty strings, empty arrays and empty objects are dropped at every level. Numbers lose trailing zeros (`85.0` → `85`). `categories` is an array: a string is split only if `categories` is listed in `Split`.
- **`content_hash`:** SHA-256 of canonical JSON (keys sorted ordinally at every level) over the SKU, the promoted fields and the attributes. Field order, whitespace and number formatting in the feed don't change it.
- **`Json`:** `Path` (relative to the working directory), `Pattern` (several allowed, separated by `;`, for example `*.json;*.jsonl`) and `Recursive`. A file is either one JSON array, read incrementally so a large file is never loaded whole, or JSON Lines (`.jsonl` / `.ndjson`, or any file whose first character is `{`). A bad line or array item is reported with its location (`feed.jsonl:40`, `products.json[12]`). A syntax error inside an array ends that file, but the records before it and the other files still come through. A missing folder fails the sync.

How the Experience Edge source reads (`ExperienceEdgeCatalogSource` in `Memorith.Connectors.Sitecore.ExperienceEdge`, T4d.3):

- **Endpoint and authentication:** `Catalog:Edge:ApiKey` is sent as the `sc_apikey` header to `https://edge.sitecorecloud.io/api/graphql/v1`. Alternatively, `Catalog:Edge:ContextId` is sent as the `sitecoreContextId` query parameter to `https://edge-platform.sitecorecloud.io/v1/content/api/graphql/v1`. Exactly one of the two is set; `Endpoint` overrides the URL. Both are secrets (user-secrets, the environment, or the AppHost's `Catalog:Edge:*` user-secrets, which it forwards to the workers only).
- **One query per kind** (`Queries`): a `search` for items under `Root` (`_path` CONTAINS) whose template or a base template is `Template` (`_templates` CONTAINS), in `Language` (`_language`), selecting `id name path url { path } fields { name jsonValue }`. Root and template ids are passed as written in the configuration. A kind may instead give its own GraphQL document (`Query`), which receives `$first`, `$after`, `$language` (plus `$root` / `$template` when set) and must return `search { pageInfo results }`.
- **Paging:** `first` = `PageSize` (default 50; at most 1,000), then `after` = the last `pageInfo.endCursor` while `hasNext`. An empty page ends the kind. A cursor that is missing or repeats while `hasNext` is true fails the read instead of looping.
- **Normalization:** `id` → the item id as a lower-case GUID with dashes (`IdFormat` `D`, as the Content SDK gives a page's item id; or `N`); `name` / `path` → `itemName` / `itemPath`; `url { path }` → `url`; each field → a property named after the field, camel-cased by default (`DirectFromDXB` → `directFromDXB`; `CamelCaseFieldNames`). Values are unwrapped: `{ "value": x }` → `x` (image → `{ src, alt, ... }`), and a linked item (multilist, droplink) → its label (`LinkLabelField`, else its display name, else its name). A field never replaces `id`.
- **Relations:** a kind's `Links` write the linking item's id into each linked item, under `Attribute` (a destination's `Hotels` → `destinationId` on each hotel option). An item linked from several items gets an array, which `ContextRelation` matches too. Kinds with links are read first. A kind with `LinkedOnly` emits only the items some link reaches, so it is collected through the linking items and the root and template only narrow the search (Skywings has an upstream hotel option, `Data/Hotels/Luxury Resorts`, that no destination links). `LinkedOnly` needs another query with `Links`.
- **Failures:** 429, 408, 5xx, timeouts (`Timeout`, default 30 s per attempt) and network errors are retried with exponential backoff and jitter, or after `Retry-After` (`Retry:MaxAttempts` 6, `BaseDelay` 1 s, `MaxDelay` 30 s). The source's HTTP client has no standard resilience handler, so retries don't stack. Any other HTTP error, GraphQL `errors` in a response (for example "query is too complex": lower `PageSize`) or retries running out fail the whole read with `ExperienceEdgeException`, so the sync fails before missing-product handling and nothing is deactivated after a partial read.
- **Full sync only:** no webhooks. Items removed in Sitecore are handled by `Catalog:Sync:MissingProducts`.
- **Telemetry:** span `catalog.edge.page` and counters `memorith.catalog.edge.requests` (`http.response.status_code`) and `memorith.catalog.edge.retries`, all tagged with `memorith.catalog.kind` (source `Memorith.Catalog.Edge`), next to the sync's own `catalog.sync` span and HttpClient instrumentation.

How the sync runs (`CatalogSync` in `Memorith.Infrastructure.Catalog`, T1.3):

- **Triggers:** the CatalogSync worker role runs it on a schedule (`Catalog:Sync:Enabled`, `Tenant` (a tenant name), `Interval` default 1 h, `RunOnStart`). On demand: `Memorith.Workers sync-catalog --tenant <name>`, which runs one sync with publish-only messaging and exits. The field map is app configuration, so one Workers deployment syncs one tenant's catalog.
- **One run at a time per tenant:** a Postgres session advisory lock (`pg_try_advisory_lock`) is held for the run; a second run (another pod, or the CLI during a scheduled run) logs and skips instead of racing on the unique SKU index.
- **Upsert:** records are mapped and upserted by `(tenant_id, sku)` in batches (`BatchSize`, default 200). A product whose `content_hash` is unchanged is not written. Each batch is one transaction holding the product rows and one `CatalogChanged(Upserted)` per created or changed product (Wolverine outbox), run inside the execution strategy with a fresh DI scope per attempt (§6.3). Unreadable or unmappable records are counted and skipped; for a duplicate SKU in one run the first record wins.
- **Missing products** (`Catalog:Sync:MissingProducts`): `Keep` (default) leaves them as they are, so a partial or broken feed never deactivates the catalog. `Deactivate` sets `is_active = false` and `removed_at` and publishes `CatalogChanged(Removed)`, only for products from the same source, and not at all in a run that had a record without an identifiable SKU. A removed product that reappears is restored, even if its content is unchanged. Rows are never deleted.
- **Embedding text** (`Catalog:Embedding:Fields`, default `name`, `brand`, `categories`, `description`): fields in the listed order, each a promoted field (`sku`, `name`, `brand`, `categories`, `description`) or an attribute by source name (case-insensitive). The name is a plain first line; other fields are `field: value` lines; arrays are joined with `, `; objects and empty values are skipped; at most 8,000 characters.
- **Embeddings:** after the upsert, every non-removed product whose stored `product_embedding` is missing or has another `text_hash` or `model` is embedded through the `Embedding` role (512 dimensions) in batches (`EmbeddingBatchSize`, default 100 texts per call), attributed to the tenant through `AiCallContext`. A second sync with no changes makes no embedding call. On `BudgetExceededException` (or a provider failure after retries) embedding stops for the run, the remaining products are counted as deferred and picked up by the next run, and the sync still succeeds. Products whose embedding text is empty are not embedded.
- **`CatalogChanged`** is consumed by a no-op `CatalogChangedHandler` in the Workers (debug log plus Wolverine's per-message span and metrics). Nothing rebuilds or invalidates recommendations from it (ADR-0011, §5.4). Messages published by `sync-catalog` against a database where the workers have never run (so the partition queue tables don't exist yet) stay in the outbox until a worker's durability agent recovers them.
- **Telemetry:** span `catalog.sync` (source `Memorith.Catalog`); counters `memorith.catalog.products.upserted` (`change` = created / updated), `.unchanged`, `.failed`, `.removed`, `.embedded`, `.embedding_deferred`; histogram `memorith.catalog.sync.duration`. All carry `memorith.tenant_id`.

---

## 8. AI abstraction

All LLM access goes through `Microsoft.Extensions.AI` (`IChatClient`, `IEmbeddingGenerator`) with a **model per job** ([ADR-0003](../adr/0003-llm-abstraction.md), [ADR-0004](../adr/0004-model-roles.md)). The models are compared in [llm-cost-analysis.md](../llm-cost-analysis.md).

```jsonc
"Ai": {
  "Providers": {
    "openai": { "Type": "OpenAI", "ApiKey": "<secret>" },
    "local":  { "Type": "Ollama", "Endpoint": "http://localhost:11434" }
  },
  "Roles": {
    "Extraction":    { "Provider": "openai", "Model": "gpt-6.1-terra", "ReasoningEffort": "none", "MaxOutputTokens": 600 },
    "Consolidation": { "Provider": "openai", "Model": "gpt-6-luna", "ReasoningEffort": "none", "MaxOutputTokens": 400 },
    "Rerank":        { "Provider": "openai", "Model": "gpt-6-luna", "ReasoningEffort": "none", "MaxOutputTokens": 500, "EnabledSlots": [] },
    "Embedding":     { "Provider": "openai", "Model": "text-embedding-3-small", "Dimensions": 512 },
    "Playground":    { "Provider": "openai", "Model": "gpt-6-luna", "ReasoningEffort": "none", "MaxOutputTokens": 600 },
    "Assistant":     { "Provider": "openai", "Model": "gpt-6.1-terra", "ReasoningEffort": "none", "MaxOutputTokens": 400 },
    "Ask":           { "Provider": "openai", "Model": "gpt-6.1-terra", "ReasoningEffort": "none", "MaxOutputTokens": 600 }
  },
  "Extraction": { "Mode": "Eager" },
  "Budget": { "DailyTokenLimitPerTenant": 5000000 },
  // Optional; indicative defaults for gpt-6-luna, gpt-6.1-terra, the retired gpt-5-nano and gpt-5-mini, and text-embedding-3-small are built in.
  "Pricing": { "gpt-6-luna": { "InputPerMillion": 0.10, "CachedInputPerMillion": 0.01, "OutputPerMillion": 0.50 } },
  // Optional; these are the defaults.
  "Resilience": { "AttemptTimeout": "00:01:00", "MaxRetryAttempts": 3, "BaseDelay": "00:00:01" }
}
```

- Provider `Type` is `OpenAI`, `Ollama` or `OpenAICompatible` (with `Endpoint` and an optional `ApiKey`). All three use the OpenAI chat-completions client; Ollama is reached through its OpenAI-compatible `/v1` endpoint.
- `IAiRoleResolver` (Core) returns a cached client per role. Its pipeline, outermost first: role defaults (model, reasoning effort, `MaxOutputTokens` as a hard cap, embedding `Dimensions`) → budget guard and usage metrics → OpenTelemetry (`UseOpenTelemetry`) → retry and per-attempt timeout → provider. The tenant comes from the ambient `AiCallContext`, which can also re-tag calls as `Playground`.
- Metrics on the `Memorith.Ai` meter: `memorith.ai.tokens` (tags `role`, `model`, `tenant`, `token_type` = input / cached_input / output) and `memorith.ai.cost_usd` (estimated from `Ai:Pricing`).
- The budget counter is behind `IAiBudgetStore`; the default is in-memory per process, so with several instances each enforces the limit separately until a shared store replaces it.

- Model names are configuration. gpt-5-nano is the starting point; gpt-5-mini is used only if nano fails the golden extraction test set. It did for `Extraction` (T2.6: recall 0.59–0.68 against the 0.75 bar), so `Extraction` defaulted to gpt-5-mini and the other chat roles to gpt-5-nano ([evaluation](../evaluation/extraction-2026-11-06.md), ADR-0004 notes). OpenAI shut both down on 2026-12-11; since 2026-12-27 the defaults are their listed replacements: gpt-6.1-terra for `Extraction`, `Assistant` and `Ask`, gpt-6-luna for `Consolidation`, `Rerank` and `Playground` (prices and effect in [llm-cost-analysis.md](../llm-cost-analysis.md) §2). Neither has been through the golden set yet.
- **The lowest reasoning effort the model accepts is required**: `minimal` for the gpt-5 family, `none` for gpt-6-luna and gpt-6.1-terra (which reject `minimal`). Reasoning tokens are billed as output. Microsoft.Extensions.AI has no `minimal` level (its `None` maps to `"none"`, which gpt-5 rejects), so `minimal` is sent through the OpenAI raw request options; other levels use `ChatOptions.Reasoning`.
- The stable system prompt and schema come first in every request, so providers can bill them at the cheaper cached-input rate.
- Every call is wrapped in retry (429, 5xx, timeouts) and per-attempt timeout policies (Polly, in the `IChatClient` pipeline rather than at the HTTP layer, so they apply to any provider; the OpenAI SDK's own retries are off) and records tokens and cost through OpenTelemetry. Streaming calls are not retried.
- If the budget is exceeded or the provider is down, extraction pauses (signals queue up), recommendations continue without LLM rerank, and the assistant answers with a fixed fallback text (the visitor's message is still stored).
- **The `Assistant` role** (T4d.5) answers the site's chat on the conversation path (§3), through `AssistantResponder` (Infrastructure):
  - prompt `assistant.v1`, a generic template, with the pack's fragment (`verticals/assistant.{pack}.v1.md`) inserted at `{{vertical}}`. Which template and fragment a pack uses are the pack values `assistantPrompt` (default `assistant.v1`) and `assistantFragment`; a pack without a fragment gets its `description` there instead. The system message is fixed per pack, so prompt caching applies;
  - the guest's active, unexpired facts as context, newest first, at most `Assistant:MaxFacts` (default 50), numbered `F1`, `F2`, … with companions named, all defused like extraction's input;
  - the visitor's text only inside `<shopper_text>`, after email redaction (the same text that is stored);
  - strict structured output `{ reply, facts_used }`, where `facts_used` are fact numbers, mapped back to fact ids (unknown numbers are dropped);
  - the lowest reasoning effort and a hard `MaxOutputTokens` cap (400);
  - the same daily budget as the other roles. On `BudgetExceededException`, an unusable answer, or any provider failure after retries, the reply is the fixed `Assistant:FallbackReply` (outcome `fallback`); the visitor's message is already stored by then.

  It is never called on the recommendations read path: `RecommendationReader` has no model access, and a test enforces it.
- **The `Ask` role** (T4d.11) answers `POST /v1/ask` through `AskResponder` (Infrastructure). It is a role of its own, not the `Assistant`'s, because its prompt carries the catalog and its answer the citations, so it may need another model or output cap:
  - prompt `ask.v1`, a generic template, with the pack's fragment (`verticals/ask.{pack}.v1.md`; pack values `askPrompt`, default `ask.v1`, and `askFragment`; without a fragment, the pack's `description`);
  - then the catalog as its own message inside `<catalog>`, rendered by `AskCatalogBuilder`: the tenant's active items (not inactive, not removed; stock doesn't matter), in byte order of kind, name and id, numbered `C1`, `C2`, …, each with the fields of its kind (`Ask:Kinds:{kind}:Fields`; by default the kind's embedding fields, filterable attributes and `price`), HTML removed, values cut at `Ask:MaxValueLength` (400). A kind with `Ask:Kinds:{kind}:Parent` (travel: hotel options, `destinationId`) shows the item it belongs to. The system message and the catalog form a prefix that stays byte-identical while the catalog doesn't change, so prompt caching applies;
  - then the site language (a validated tag), today's date and the question, only inside `<shopper_text>` after email redaction;
  - strict structured output `{ answer, covered, sources }`: `[Cn]` markers in the answer are renumbered to `[1]`, `[2]`, … in order of first mention, markers of unknown items are dropped, and up to `Ask:MaxExtraCitations` (3) further `sources` are appended (the closest items when `covered` is false);
  - the lowest reasoning effort and a hard `MaxOutputTokens` cap (600), and the daily budget. On `BudgetExceededException`, an unusable answer or a provider failure the answer is `Ask:FallbackAnswer` (outcome `fallback`).

  The catalog must fit: at most `Ask:MaxItems` (200) items and `Ask:MaxCatalogChars` (60,000) characters. A larger catalog is cut with a warning (risk #27). It is not called on the read path either, and the same architecture test covers it.
- **Prompt versions per pack** (T3c.2): `extraction.v3` is a generic template, and the pack's fragment (`verticals/{pack}.v{n}.md`) is inserted into the system message. The prefix is constant per pack, so prompt caching still works. `fact_audit.actor` records both, for example `gpt-5-mini/extraction.v3+travel.v1`.
- Changing the embedding model triggers a background re-embed. Vectors store their `model`, so two models can coexist during a migration.

---

## 9. API surface (v1)

| Method & path | Caller | Purpose |
|---|---|---|
| `POST /v1/events` | Head (server-side), external assistant | Single or batched signals. Idempotent via `eventId` |
| `GET /v1/recommendations/{guestRef}?slot&limit&context&guestRefKind` | Head, Sitecore Personalize Connection (§6.1) | Read path (§5.3). Scope `recommendations:read`; `slot` default `home`, `limit` 1–`MaxLimit` (default 10); unknown guests get popular items |
| `POST /v1/assistant/{guestRef}/turns?guestRefKind` | Head (server-side chat route) | Conversation path (§3, T4d.5). Scope `assistant:write`, rate limited per client (`RateLimiting:Assistant`). Body `{ turnId, sessionId?, text, consent? }`; stores the text as a CHAT signal (idempotent on `turnId`) and returns `{ turnId, outcome, reason?, reply, factsUsed[] }` |
| `POST /v1/ask` | Head (server-side "ask the site" route) | Ask (§3, T4d.11). Scope `ask:write`, rate limited per client (`RateLimiting:Ask`). Body `{ q, locale?, guestRef?, guestRefKind?, questionId?, sessionId?, consent? }`; returns `{ outcome, reason?, answer, covered, citations[{ n, itemId, kind, title, url, snippet }], stored }` |
| `GET /v1/guests/{guestRef}/facts` | Admin, head, assistant | List active facts, with provenance |
| `POST /v1/guests/{guestRef}/facts` | Head, assistant | Explicit facts ("remember my size is 43", "we always fly from DXB") |
| `DELETE /v1/guests/{guestRef}/facts/{id}` | Admin, visitor self-service | Forget one fact |
| `POST /v1/guests/{guestRef}/search` | Assistant | Semantic search over the guest's memory |
| `POST /v1/guests/{guestRef}/erase` | DSR process, demo reset | GDPR erasure (T5.1, §13). Scope `guests:erase`. Marks the guest erasing at once and returns 202 with `{ erasureId, status, cdp, requestedAt, completedAt, statusUrl }` and a `Location` header; asking again while it runs returns the same erasure. 404 for an unknown reference (also after erasure: the identities are gone) |
| `GET /v1/erasures/{erasureId}` | DSR process, demo reset | The erasure's status: `pending`, then `completed` with the CDP outcome. Scope `guests:erase` |
| `GET /v1/insights/segments?trait&since` | Memorith MCP, marketing tooling | Aggregates only (T4d.9): guest counts per trait value now and at `since`, and their change. Scope `insights:read`. Groups below `Insights:MinGroupSize` (default 20) are never returned; synthetic guests excluded |
| `GET /v1/insights/trend?trait&value&since` | Memorith MCP | One segment's guest count at `since`, every day after it, and now (T4d.9). Scope `insights:read`. A count below the minimum group size is null |
| `POST /v1/segments/{id}/recommendations` | Campaign tooling | Batch recommendations for an offline channel (§5.5) |
| `POST /v1/webhooks/personalize`, `/v1/webhooks/ordercloud` (optional, retail) | Sitecore Personalize, Sitecore OrderCloud | Verified with a signature or shared secret |
| `GET /admin/v1/guests/{guestRef}` (future) | Sitecore Marketplace app | Read-only guest facts for the SitecoreAI portal ([§10.5](#105-future-sitecore-marketplace-app)) |
| `GET /health/live`, `/health/ready` | Kubernetes | Probes |

Authentication is by API key per client (scoped to tenant and permissions) for machine callers, and OAuth2 client credentials for admin. The API is described by OpenAPI (built into ASP.NET Core, served at `/openapi/v1.json`) and versioned through the URL prefix.

API keys (T2.1): a key is `mk_` plus 32 random bytes in base64url, sent as `X-Api-Key` (or `Authorization: Bearer`). The `api_client` row holds only the key's SHA-256. A slow password hash adds nothing for a 256-bit random secret, and SHA-256 keeps the per-request lookup to one indexed equality match. That lookup is the one tenant-owned query that skips the tenant filter, because the key is what decides the tenant. The authentication handler then sets the request's `ITenantContext`, and nothing in the request can choose another tenant. Scopes: `events:write` (`POST /v1/events`), `memory:read` (list and search facts), `memory:write` (add and forget facts), `recommendations:read` (`GET /v1/recommendations/{guestRef}`, rate limited per client by `RateLimiting:Recommendations`) `assistant:write` (`POST /v1/assistant/{guestRef}/turns`, rate limited per client by `RateLimiting:Assistant`, default a burst of 50 and 10 per second) `ask:write` (`POST /v1/ask`, `RateLimiting:Ask`, the same defaults; a write scope because every question is a billed model call and may be stored), `guests:erase` (`POST /v1/guests/{guestRef}/erase` and `GET /v1/erasures/{erasureId}`, T5.1; for a data-subject-request process or the demo reset, never a site head, so `create-api-key` leaves it out unless it is named with `--scope`) and `insights:read` (`GET /v1/insights/*`, T4d.9; the Memorith MCP server's key needs only this scope). A key keeps the scopes it was created with, so a key made before a scope existed needs a new key for it; a missing scope returns 403, and a wrong, unknown or revoked key returns 401. Development keys come from `Memorith.Workers create-api-key --tenant <name> --name <client>`, which prints the key once.

Memory API (T2.5), `/v1/guests/{guestRef}/...`:
- **Guest lookup:** `guestRef` with the `guestRefKind` query parameter (`browser_id` by default, `cdp_guest_ref`, or one of the tenant's identity providers; a hashed provider's ref is hashed before the lookup), looked up only in the key's tenant through `IGuestFinder` (read-only, follows one merge hop). An unknown guest, or one being erased, is 404 and is never created. Responses carry fact ids but never the internal guest id.
- **`GET .../facts`:** newest first; active facts by default, `status=<status>|all`, `type=<type>`, `offset` + `limit` (1–100, default 50), `nextOffset` in the response. Enum values are lower snake case as stored (`life_event`, `superseded`).
- **`POST .../facts`:** body `type`, `subject`, `predicate`, `value` (any JSON), `text`, optional `confidence` (default 1.0), `expiresAt`, `consent.personalization`. Guards before anything is stored: the consent gate (`IConsentProvider`; 422 `no_consent`), a keyword guard for the sensitive categories (`SensitiveCategories`; 422 `sensitive_category`), and email redaction in `text` and `value`. The text is embedded through the `Embedding` role before the transaction, so no transaction waits on a model. Then `IFactWriter.AddExplicitAsync` runs one transaction: lock the guest row (`SELECT ... FOR UPDATE`), skip if an equal active fact (type, subject, predicate, jsonb value) exists (200 with that fact), otherwise insert the fact (source `explicit`, Candidate → Validated → Active), a `fact_audit` ADD row (actor `api/{client name}`) and a `MemoryChanged` (`Source = Explicit`) outbox message, then commit (201). The full ADD / UPDATE / DELETE decision is the T2.4 write cycle's.
- **`DELETE .../facts/{factId}`** ("forget this fact") is a privacy delete, not a row delete: `MemoryFact.Erase` (Active, Superseded or Expired → Erased; text, value and embedding cleared). In the same transaction the fact's earlier `fact_audit` rows lose their `before`/`after` snapshots (who, what and when stay), a DELETE audit row with no `before` is added, and `MemoryChanged` is published. The erased row is hard-deleted later by retention (T5.2). 204, also for an already erased fact (nothing is written again); 404 for an unknown fact or a fact of another guest; 409 for a fact that was never active.
- **`POST .../search`:** body `query`, `limit` (1–50, default 10), optional `minScore` (cosine similarity 0–1). The query is embedded through the `Embedding` role (billed to the tenant), then raw SQL `ORDER BY embedding <=> @q` over the guest's active facts. A used-up AI budget or a missing Embedding configuration returns 503.
- Both writes run inside `CreateExecutionStrategy().ExecuteAsync` with a DI scope per attempt (§6.3).
- **Telemetry:** spans `memory.facts.list|add|delete`, `memory.search` (source `Memorith.MemoryApi`) and `memory.facts.add_explicit|erase|search` (source `Memorith.Memory`); counters `memorith.memory_api.requests` (`operation`, `outcome`) and `memorith.memory.facts.written` (`action`, `source`); histogram `memorith.memory_api.search.hits`.

Assistant API (T4d.5), `POST /v1/assistant/{guestRef}/turns`:
- **Intake:** the turn becomes an event `{ eventId: "assistant:{turnId}", kind: CHAT, text, sessionId, consent }` and goes through the same `EventIntake` as `POST /v1/events`: consent gate, guest resolved or created, email addresses redacted, the signal and its `SignalReceived` in one transaction. The `assistant:` prefix keeps turn ids apart from the caller's event ids. `turnId` is at most 240 characters, `text` at most `Assistant:MaxTextLength` (default 2,000).
- **Outcomes** (always 200 once the request is valid):
  - `answered`: stored, and the reply comes from the `Assistant` role (§8), with `factsUsed` (id, type, subject, predicate, value, text) for the facts the model says it relied on;
  - `fallback`: stored, but no model answer; `reply` is `Assistant:FallbackReply` and `reason` is `budget_exceeded`, `invalid_output` or `ai_unavailable`;
  - `duplicate`: a repeated `turnId`; nothing is stored, no model is called, and `reply` is null (the head shows the reply it already has);
  - `dropped`: no personalization consent (`no_consent`) or an erased guest (`guest_erased`); nothing is stored (without consent not even a new guest), no model is called, and `reply` is null.
- **Not stored:** the reply. Only the visitor's words become facts, through the memory path. The endpoint reads facts but no recommendation cache, and the history of the conversation is not sent to the model: each turn is answered from the facts and the new message.
- **Telemetry:** span `assistant.turn` (source `Memorith.Assistant`) with the outcome, reason and fact counts; counter `memorith.assistant.turns` (`outcome`, `reason`) and histogram `memorith.assistant.reply.duration`. Tokens and cost are the AI pipeline's metrics with `role = Assistant`. The intake counts the turn in `memorith.events.received` as a CHAT event.

Insights API (T4d.9), `GET /v1/insights/segments` and `GET /v1/insights/trend`:
- **What is counted:** a **segment** is one value of one trait of the pack's trait map (`travelParty = friends`), from the same projection the CDP Sync Worker sends (`CdpTraitProjector`, §6.2): active facts about the guest (or a companion under the pack's policy), aggregates and the trait's `values` categories. Date traits (`lastMemoryUpdate`) are not segments; a list trait puts the guest in one segment per listed value. Values are compared lower-case.
- **History:** the Insights recorder (`TraitMembershipRecorder`, `MemoryChangedInsights` handler on every Workers process with `Insights:Record:Enabled`, default true) projects the guest on each `MemoryChanged` and keeps `trait_membership` in step: a segment the guest left is closed, a new one opened. It shares the chain and transaction of the profile update and the CDP sync. A refused consent closes every segment, as do a merge (the target gets its own `MemoryChanged`) and an erasure, which then deletes the rows. Synthetic guests are never recorded. `Memorith.Workers backfill-insights [--tenant <name>]` records every active guest once, for memory older than the recorder; a backfilled segment starts at the guest's last memory change.
- **Segments:** `trait` (optional; the pack's spelling, case-insensitive; 400 for a trait the pack doesn't segment by) and `since` (a duration such as `7d`, `24h` or `90m`, or an ISO 8601 date or time; default `7d`, at most `Insights:MaxLookback`, 90 days). Returns `{ since, until, minGroupSize, traits[], segments[{ trait, value, count, previousCount, change, isNew }] }`, largest first: `count` at `until` (now), `previousCount` at `since`.
- **Trend:** `trait`, `value` and `since` as above; `points[{ at, count }]` at `since`, each day after it, and now.
- **Privacy (§13):** a count below `Insights:MinGroupSize` (default 20; per tenant `Insights:Tenants:{tenantId}:MinGroupSize`; never below 2) is never returned: such a segment is left out of `segments`, a past count below it is null (and the segment `isNew`), a trend point below it is null. No guest id, fact or text leaves the endpoint. Successive counts can still differ by one guest; the key holder sees aggregates only, and the minimum keeps each published group from describing a few visitors.
- **Telemetry:** source and meter `Memorith.Insights`: spans `insights.record`, `insights.segments`, `insights.trend`; counters `memorith.insights.records` (`outcome`: recorded, unchanged, guest_inactive, synthetic; `trigger`), `memorith.insights.reads` (`operation`, `outcome`) and `memorith.insights.suppressed` (segments or points hidden by the minimum).
- **Memorith MCP server** (`src/Memorith.Mcp`, executable `memorith-mcp`): stdio MCP server (C# MCP SDK, Apache-2.0) for a local client such as Claude Desktop or Cursor. Tools `list_memory_segments(since?, trait?)` and `segment_trend(trait, value, since?)`, both read-only; each returns the endpoint's JSON, and an API refusal becomes a tool error the agent can read. Settings `Memorith__BaseUrl` and `Memorith__ApiKey` (a key with only `insights:read`); it has no database access and no other Memorith dependency. Example client configuration and the act-6 prompt: `samples/verticals/travel/agent/`.

Ask API (T4d.11), `POST /v1/ask`:
- **Request:** `q` (required, at most `Ask:MaxQuestionLength`, default 500), `locale` (optional language tag such as `en-GB`: letters, digits and `-`, at most 35 characters, because it goes into the prompt outside the question's delimiters), and optionally `guestRef` with `guestRefKind`, `questionId` (at most 240 characters), `sessionId` and `consent`.
- **Stateless by default:** without `guestRef` nothing is stored, no guest is created, and neither logs nor telemetry carry the question. With `guestRef`, the question goes through `EventIntake` as `{ eventId: "ask:{questionId}", kind: CHAT, text, sessionId, consent }`, as an assistant turn does: the consent gate (without consent nothing is stored, not even a new guest), email redaction, dedupe on `questionId` (a new id is made when it is missing, so retries without one may store twice). `stored` says whether it was stored. The answer is the same either way, and it never uses the guest's facts (a possible later step).
- **Outcomes** (always 200 once the request is valid):
  - `answered`: `answer` with `[n]` markers that index `citations` (1-based); `covered` is false when the catalog doesn't answer the question, and the citations are then the closest items;
  - `fallback`: `answer` is `Ask:FallbackAnswer`, no citations, `covered` null; `reason` is `budget_exceeded`, `invalid_output`, `ai_unavailable` or `no_catalog` (the tenant has no active items; no model call).
- **Citations:** `{ n, itemId, kind, title, url, snippet }`. `itemId` is the catalog id (`sku`), as in recommendations. An item of a kind with a parent is titled `"{name} ({parent name})"` and linked to the parent's page; the snippet is the description, cut at `Ask:SnippetLength` (200).
- **Not cached:** each question is a model call (the provider's prompt cache makes the repeated prefix cheap). Caching answers per normalized question and catalog version is left open until usage shows repeats.
- **Telemetry:** span `ask.question` (source `Memorith.Ask`) with the outcome, reason, `covered`, catalog size, truncation, citation count and whether the question was stored; counter `memorith.ask.questions` (`outcome`, `reason`, `covered`) and histogram `memorith.ask.answer.duration`. Tokens and cost: the AI pipeline's metrics with `role = Ask`.

---

## 10. Admin panel

→ [04-admin-panel.html](../diagrams/04-admin-panel.html) · [19-playground-dry-run-sequence.html](../diagrams/19-playground-dry-run-sequence.html)

**Memorith Admin** is a Blazor Web App in the same solution ([ADR-0012](../adr/0012-blazor-admin-panel.md)). It calls `Memorith.Core`, `Memorith.Core.Recommendations` and the extraction pipeline **in-process**, so the playground behaves exactly like production. It reads guest data through a read-only DB role; changes go only through explicit, logged admin actions.

### 10.1 Modules
| Module | What it does |
|---|---|
| **Memory Inspector** (live mode of the guest explorer, T4d.7) | One guest, refreshed every `Admin:Inspector:PollInterval` (2 s) from `fact_audit`. New, superseded, reinforced and deleted facts are highlighted with type, subject, `about`, source and time. It has a compact layout for showing next to the site in the demo. Routes: `/inspector/{tenant}/{guest}` (follows a merge into another guest), `/inspector/{tenant}?kind=&value=` (a guest reference, resolved on every poll) and `/inspector/{tenant}` (the tenant's latest seen guest, personas excluded). An interactive server page without prerendering. Read-only (`CanView`); `admin_access_log` is written once per opened guest, and polls read through `IMemoryInspectorSource` without logging |
| **Guest explorer** | Search by CDP guest ref, browser ID, a site login identity (for example the Sitecore OrderCloud user ID) or email (hashed before lookup). The guest page has tabs for active facts (type, value, confidence, valid from/to, source), a timeline of superseded and expired facts with the `fact_audit` history, provenance (the signals behind each fact), behaviour aggregates, guest-profile filters and the CDP traits from the last sync. Actions: add or delete a fact; trigger erasure (`PrivacyOfficer` only) |
| **Recommendation playground** | Pick a real guest (dry run) or a persona; choose the slot and context item; see which fact rules fired; override scoring weights, turn rerank on or off and pick the model. Shows the ranked list with a score breakdown (vector similarity, affinity, co-purchase, boosts), the items filtered out and why, explanations, latency, and tokens/$ when rerank runs. Two configurations can be compared side by side |
| **Extraction playground** | Paste a chat transcript or text and see the candidate facts and the ADD / UPDATE / DELETE decisions against a guest or persona. Compare models (e.g. gpt-5-nano vs gpt-5-mini) with cost per call. A case can be saved to the golden test set in `tests/Memorith.Evaluation` |
| **Personas** | Synthetic test guests, built from facts, a pasted transcript or a cloned and anonymized real profile. Scoped to a tenant and excluded from CDP sync and metrics |
| **Ops overview** | LLM tokens and $ by role and tenant, queue lag, cache hit ratio, CDP sync errors, budget-guard status. Deeper analysis links out to Grafana or the Aspire dashboard |

**Guest explorer and access log (T3b.2, T3b.3):**
- **Pages** (`/guests`, `/guests/{tenantId}/{guestId}?tab=facts|timeline|provenance|aggregates|profile|cdp`) are **static server-rendered**, not interactive: one request is one load of one tab and one `admin_access_log` row, with no prerender double-load. The search posts its form, so an email never appears in a URL; it is hashed with the tenant's identity provider (`IdentityProvider.StoredValue`) before the lookup. Search kinds: `browser_id`, `cdp_guest_ref`, the tenant's identity providers (`Identity:Providers`), and the internal guest id. A merged guest opens its merge target, with a note.
- **Logging:** every page that shows guest data derives from `GuestDataPage` (`Memorith.Admin.Components.Guests`), which writes a `view` row through `IAdminAudit` *before* it reads anything (`LoadGuestDataAsync`); if the write fails, nothing is shown. A missing guest is a 404 and is not logged; a search alone is not logged.
- **Masking:** `PiiMasker`, by role: without `CanEdit`, identifier values keep only their first 4 and last 2 characters (`5f0c…9b`; shorter ones are `••••`), and free text (fact text and values, signal text, CDP trait values) has emails and runs of 9 or more digits (phone, card and account numbers; dates and prices stay) replaced. Fact structure and the internal guest id are never masked. The row's `details.masked` records which view was shown.
- **Actions** (Editor; the handler checks `CanEdit` again, so a crafted post from a Viewer changes nothing): add a fact and delete (forget) one, through `IFactWriter`, so through the write cycle, its `fact_audit` row (actor `admin/{user}`) and `MemoryChanged` in the outbox, in one transaction. An `edit` row (`operation`, the fact's type, subject and predicate or its id; never the value) is written first. An added fact passes the Memory API's gates: sensitive categories refused, emails redacted, and no fact for a guest with a recorded refusal of personalization or profiling (the extraction rule). Forms post back and redirect (post/redirect/get). Admin therefore registers persistence, messaging (`PublishOnly`), AI (the `Embedding` role) and the fact store, like the API. **Erasure** (PrivacyOfficer, `CanErase`, T5.1): the guest page of an active guest shows "Erase guest", a disclosure with a confirmation checkbox the handler requires (no script). The handler checks `CanErase` again, writes an `erase` row first, then starts the erasure through `GuestErasureRequests`, the API's path (actor `admin/{user}`).

### 10.2 Dry-run guarantees
A playground run against a real guest:
- writes **only** an `admin_access_log` row;
- makes no fact, profile or signal writes;
- writes nothing to the session cache;
- publishes no messages and runs no CDP sync.

This is enforced by running the engine with a read-only unit of work and a no-op publisher, and covered by tests. Playground LLM calls are tagged with the role `Playground` and count against the tenant's daily budget.

### 10.3 Roles
| Role | Can |
|---|---|
| `Viewer` | See guests and facts with PII masked; no actions |
| `Editor` | Everything a Viewer can, plus unmasked view, add/delete facts, use the playgrounds and manage personas |
| `PrivacyOfficer` | Erasure and data export (subject access requests) |
| `Admin` | Admin users, tenants, settings |

Roles don't imply each other, except that every staff role can view guests with PII masked; a person can hold several roles. In code they are the authorization policies `CanView` (any staff role), `CanEdit` (Editor), `CanErase` (PrivacyOfficer) and `CanAdminister` (Admin) in `Memorith.Admin.Identity.AdminPolicies`. `CanView` is also the **fallback policy**: every page and endpoint requires a signed-in staff role unless it is explicitly anonymous (login, two-factor sign-in, access denied, error pages, health probes, static assets).

### 10.4 Admin authentication
Details are in [ADR-0013](../adr/0013-admin-authentication.md).
- **Username and password** through ASP.NET Core Identity (built into .NET, MIT):
  - passwords hashed with PBKDF2;
  - lockout after failed attempts;
  - optional two-factor sign-in with an authenticator app (TOTP);
  - the first admin is created with a CLI command or an AppHost parameter.
- **Storage: the existing Memorith PostgreSQL, not a new database server.**
  - Admin accounts live in a separate schema, `admin_identity`, with its own EF Core `DbContext`, migrations and DB role. The workers and the API can't read it.
  - The schema can move to its own database on the same server with only a connection-string change.
  - Backups and encryption at rest are the same as for the rest of Memorith.
- **Optional company sign-in later:** Entra ID, Keycloak or Okta through OpenID Connect, switched on by configuration, with roles mapped from claims.
- Visitors never sign in here; the panel is for staff only.

**Implementation (T3b.1):**
- **Code:** `AdminIdentityDbContext` (`IdentityDbContext`, snake_case tables `users`, `roles`, `user_roles`, …, roles seeded by the migration) lives in `src/Memorith.Admin/Identity` with its migrations in `Identity/Migrations` and its own history table `admin_identity.__ef_migrations_history`. Nothing else references Memorith.Admin, and an architecture test checks that Api, Workers, Infrastructure and Core don't reference it or ASP.NET Core Identity. Connection string: `ConnectionStrings:admin-identity` if set (another login, or another database), otherwise `ConnectionStrings:memorith`.
- **Migrations:** `Memorith.Admin migrate` applies them and exits. The AppHost runs it as the `admin-migrator` resource after the main `migrator` (`Memorith.Workers migrate`), and `admin` waits for both. A separate resource keeps the workers free of any admin identity reference. `seed-admin` also applies them before creating an account.
- **Sign-in:** static server-rendered Blazor pages `/account/login`, `/account/login-2fa` (authenticator code or recovery code) and `/account/two-factor` (turn TOTP on with a shared key and an `otpauth://` URI, get 10 recovery codes; turn it off). Sign-out is a `POST /account/logout` with the antiforgery token. Cookie `memorith.admin`: HttpOnly, SameSite=Lax, 8 h sliding. Interactive circuits re-check the security stamp every 30 minutes, so a locked or changed account loses open tabs too.
- **Policy from configuration** (`Admin:Identity`, bound to ASP.NET Core `IdentityOptions`): by default a password of at least 12 characters with upper case, lower case, a digit and 4 distinct characters, and a 15-minute lockout after 5 failures (`Admin__Identity__Lockout__MaxFailedAccessAttempts`, `Admin__Identity__Password__RequiredLength`, …).
- **First admin:** `dotnet run --project src/Memorith.Admin -- seed-admin --user <name> [--role <role>]...` (default role Admin). The password is never a command-line argument: it is read from the first stdin line with `--password-stdin`, then from `MEMORITH_ADMIN_PASSWORD`, then from a masked prompt when a terminal is attached. An existing user is left unchanged (exit 0), so scripts can repeat it. Exit codes: 0 created or already there, 1 failed (e.g. policy), 2 usage. Locally, the AppHost parameter `admin-password` (user-secrets; user `admin-user`, default `admin`) makes `admin-migrator` create the account once.
- **SSO** (`Admin:Sso`): `Enabled`, `Authority`, `ClientId`, `ClientSecret` (secret store only), `DisplayName`, `Scopes`, `RoleClaimType` (default `roles`), `UserNameClaimType` (default `preferred_username`), `RoleMappings` (external value → Memorith role; values that already are role names map directly), `RequireHttpsMetadata`. Authorization code flow with PKCE, through Identity's external-login cookie. The first sign-in creates a local account linked to the external login (never to an existing local account with the same name). On every sign-in the account's roles are replaced by the mapped roles, and a user with no mapped role is refused. Local accounts keep working for break-glass access.

**Database roles** (Memorith migration `AddDatabaseRoles`, admin migration `AddAdminIdentityGrants`). Both are `NOLOGIN` group roles, created if missing (roles are cluster-wide, so the guard also tolerates a concurrent migration of another database on the same server):

| Role | Gets |
|---|---|
| `memorith_app` (API, workers) | `SELECT/INSERT/UPDATE/DELETE` on all tables in `public`, sequences, and default privileges for future tables. Nothing in `admin_identity` (a test proves `SELECT` fails with `42501`) |
| `memorith_admin` (Admin) | `SELECT` on all of `public` (and future tables); `INSERT, UPDATE` on `memory_fact`; `INSERT` on `fact_audit` plus `UPDATE (before, after)` (forgetting a fact clears its earlier snapshots); `UPDATE (last_seen_at)` on `guest`, only because the write cycle's `SELECT ... FOR UPDATE` guest lock needs an UPDATE privilege (Admin never updates it); `INSERT` (only) on `admin_access_log`; full access to `cache_entry`; DML on the `wolverine` schema's tables (outbox and partition queues); full DML on `admin_identity` |

`memorith_app` also gets DML on the `wolverine` schema's tables, and loses `UPDATE`/`DELETE` on `admin_access_log`. The Memorith migration `AddAdminWriteGrants` creates the `wolverine` schema if it is missing and sets its default privileges, so the tables Wolverine creates later (as the owner, at the first start) are covered; neither service role may create objects there. Later tasks add their own grants in the migration that creates the table (personas, erasure).

How production uses them: the migrators run as the database owner (the role that creates the tables, so the default privileges apply to it). Each service connects with its own login that is a member of one group role, for example `CREATE ROLE memorith_api LOGIN PASSWORD '…' IN ROLE memorith_app;` for Api and Workers, and `CREATE ROLE memorith_admin_web LOGIN PASSWORD '…' IN ROLE memorith_admin;` for Admin. Wolverine creates its `wolverine` schema when the workers start, so the first start needs a login that may create schemas, or the schema must be provisioned by the owner. Locally and in tests everything connects as the container's superuser.


### 10.5 Future: Sitecore Marketplace app
A small Next.js app built with the Sitecore Marketplace SDK will show a guest's facts inside the SitecoreAI portal. It calls a new read-only `GET /admin/v1/guests/{guestRef}` endpoint, protected by app credentials and scoped per tenant. Every call is written to `admin_access_log`.

---

## 11. Deployment

→ [03-deployment.html](../diagrams/03-deployment.html)

| Option | How | Broker | Shared cache (L2) | Notes |
|---|---|---|---|---|
| **Local Windows** | `dotnet run --project src/Memorith.AppHost` (.NET Aspire + Docker Desktop) | Postgres transport | Postgres | Only Postgres/pgvector runs in a container. Also starts Memorith Admin and the Aspire dashboard (logs, traces, metrics) |
| **Docker Compose** | `aspire publish` → `docker-compose.yaml` | Postgres or RabbitMQ | Postgres, or Valkey (optional) | A single VM or on-prem install |
| **Kubernetes** | Helm chart in `deploy/helm` (also generated by Aspire) | RabbitMQ / Azure Service Bus / Kafka | Postgres, or Valkey for large installs | HPA on the API, KEDA on the workers, managed Postgres (Azure Flexible Server, AWS RDS/Aurora, Cloud SQL — all support pgvector) |

**Memorith Admin** is deployed as its own container in every option. In Kubernetes it has **no public ingress** by default; it is reached through an internal ingress, a VPN or an IP allow-list.

Configuration comes from environment variables and secrets (Kubernetes Secrets, Azure Key Vault, AWS Secrets Manager). Images are built with `dotnet publish /t:PublishContainer`, so no Dockerfile needs maintaining.

**Tenant settings files** (T4d.4). A deployment's business settings, such as the pack, catalog kinds, slots and CDP sink (for example `samples/verticals/travel/appsettings.travel.json`), live in a JSON file instead of a long list of variables. `MEMORITH_SETTINGS` lists such files, separated by `;`. `AddServiceDefaults` layers them just above the service's `appsettings.{Environment}.json`, so user-secrets, environment variables and the command line still override them, and later files win over earlier ones. A listed file that doesn't exist stops the start. Locally, the AppHost's `--Settings` option (relative to the repository root) passes them to Api, Workers and Admin. In a container, mount the file and set the variable.

### When to turn on Valkey
Switch the L2 cache from Postgres to Valkey (a configuration change) when any of these applies:
- More than about 10 API pods, or the cache read/write load starts to show up in Postgres metrics.
- Rate limits must be shared across pods. Without Valkey they are enforced per pod.
- Peak traffic above about 2,000 recommendation requests/s.

---

## 12. Scalability

- **The API is stateless.** It scales horizontally. The read path touches only L1/L2, and Postgres on a miss.
- **Workers are partitioned by `guestId`**, so adding consumers increases throughput without races.
- **No per-guest work for dormant guests.** Profiles are updated only on memory changes, lists are computed only for live sessions, and catalog changes cause no fan-out.
- **LLM cost is batched per guest.** Extraction runs once per closed batch, not once per event. Behaviour signals never reach the LLM. `OnReturn` mode skips one-time visitors entirely.
- **Postgres:**
  - `signal` is partitioned monthly with a retention policy (e.g. 13 months).
  - `memory_fact` is indexed by `(tenant_id, guest_id, status)`.
  - HNSW indexes are filtered by guest; `guest_profile` uses `halfvec(512)`.
  - Read replicas serve warm-ups and inline computes.
  - Very large tenants can move vectors to Qdrant through VectorData, or shard by tenant.
- **The cache can always be rebuilt.** Losing L1 or L2 (Postgres UNLOGGED or Valkey) never loses data; at worst, more lists are computed inline.
- **Backpressure:** queue depth drives KEDA. LLM concurrency is capped per tenant, and excess work waits in the broker.

---

## 13. Privacy, security and compliance

- **Consent gate:** signals for a guest without `personalization` consent are dropped at intake. Withdrawing consent triggers erasure of the facts.
- **Data minimization:** sensitive categories are filtered before storage. Emails are stored only as SHA-256 hashes in `identity_link`.
- **Provenance:** every fact links to its source signals and to the `fact_audit` history, which makes it possible to explain to a guest why a fact is stored.
- **Facts about other people** (a partner's diet, a child's age) are stored with `about` and follow the same consent, guards and erasure as the guest's own facts. They are never synced as the guest's own traits unless the trait map says so (`memoryDiet` describes the travel party).
- **Sensitive categories in any vertical:** the guard drops religion even when it comes up as a diet (halal, kosher), and health even when it comes up as a travel need (asthma, pregnancy). Packs can add guard phrases but cannot remove the built-in categories.
- **Aggregates for agents:** the Insights API and the Memorith MCP server expose counts per trait value only, never below `Insights:MinGroupSize`, and never guest ids or fact text.
- **Erasure** (T5.1, sequence [18-gdpr-erasure-sequence.html](../diagrams/18-gdpr-erasure-sequence.html)): `POST /v1/guests/{guestRef}/erase` or the Admin button.
  - **Request** (`GuestErasureRequests`, one transaction): lock the guest row (the write cycle's lock), follow a merge to the guest that holds the data, set it `erasing`, add an `erasure_request`, publish `GuestErased`. From then on intake drops the guest's events (`guest_erased`), the fact writers, the Memory API and the read path treat it as unknown, and every worker skips it.
  - **Erase** (`GuestErasedErasure` → `GuestEraser`, every Workers process, in the guest's partition and one transaction). CDP first, while the browser ids and the synced keys still exist: every sink gets a write with no traits and every key of the guest's last synced snapshots removed, once per browser id (`event`: a `MEMORITH_TRAITS` event with every key empty) and per CDP guest ref (`dataExtension`: the keys deleted). CDP keeps the older events in the profile's history (ADR-0018). A CDP failure keeps the guest erasing and its data in place; the erasure timer publishes `GuestErased` again with backoff (`Erasure:Cdp`), and after `MaxAttempts` (default 5) the data is erased anyway with `cdp = failed` for an operator. Then every row of the guest **and of the guests merged into it**: `fact_audit`, `memory_fact` (with embeddings), `signal_dedupe`, `signal`, `behaviour_aggregate`, `guest_activity`, `extraction_batch`, `guest_profile` (with its embedding), `cdp_sync_state`, `trait_membership`, `consent`, `identity_link`, and the session cache entries in the Postgres L2 (`t:{tenant}:reco:{guestId:N}:…`).
  - **Tombstone:** the guest rows stay with status `erased`, and the request is completed with the row counts and the CDP outcome. `admin_access_log` rows stay (append-only, no PII). Message bodies in Wolverine's tables carry ids only.
  - **Not deleted:** session cache entries in Valkey or a process's L1. Nothing resolves to the erased guest any more, so they are unreachable, and they expire with their TTL (risk #28).
  - **Verified** by `ErasureScenarioTests`: after the demo persona's two devices, merge, chat and cached ranking, a scan of every table in every schema finds none of her identifiers, texts or facts, and her guest ids only in the tombstone, the access log and Wolverine's tables.
- **Admin access:** every view, export, edit, erasure and playground run on a real guest is written to `admin_access_log`. `Viewer` sees PII masked. Only `PrivacyOfficer` can erase or export. Admin accounts are kept apart from guest data (separate schema and DB role).
- **Retention:** configurable TTLs per signal kind, per fact type, and for pending `OnReturn` text.
- **Security:**
  - TLS everywhere; Postgres encrypted at rest.
  - API keys are hashed and scoped.
  - Rate limiting uses the ASP.NET Core rate limiter (per pod, or shared through Valkey).
  - Webhook signatures are verified.
  - Text sent to the LLM goes through a JSON schema and the model output is validated, so prompt injection can't change system behaviour.

---

## 14. Observability

OpenTelemetry traces, metrics and logs are built in through Aspire ServiceDefaults and exported over OTLP to any backend (Aspire dashboard locally; Grafana/Tempo/Loki, Azure Monitor or Datadog in production). Key metrics:
- Events/s
- Queue lag per message type
- Extraction batch latency and batches skipped by the pre-filter
- Facts added/updated/deleted
- Profile builds and embeddings (built / unchanged; embedded / reused / deferred)
- LLM tokens and **$ by role, model and tenant**
- Recommendations p95, split into warm and cold miss
- L1/L2 hit ratio
- CDP sync failures
- Erasures (`memorith.erasure.requests`, `memorith.erasure.runs` by outcome and CDP outcome); an erasure with `cdp = failed` needs an operator
- Insights (`memorith.insights.records`, `memorith.insights.reads`, `memorith.insights.suppressed`)

---

## 15. Solution layout (proposed)

```
Memorith.slnx
src/
  Memorith.AppHost/                .NET Aspire orchestration (local + publish)
  Memorith.ServiceDefaults/        OTel, health checks, resilience
  Memorith.Api/                    ASP.NET Core minimal APIs
  Memorith.Admin/                  Blazor Web App: guest explorer, playgrounds, personas, ops overview
  Memorith.Workers/                Ingestion, Extraction, Recommendation, RecommendationJobs, CdpSync, CatalogSync handlers
  Memorith.Core/                   Domain: Guest, Signal, MemoryFact, GuestProfile, Product (catalog item), write cycle, VerticalPack model
  Memorith.Core.Recommendations/   Candidates, filters, fact rules, scoring, template explanations (used by API + workers)
  Memorith.Infrastructure/         EF Core + Npgsql + pgvector, HybridCache (Postgres / Valkey L2), Wolverine, AI providers, prompts, built-in vertical packs (Verticals/retail, Verticals/travel)
  Memorith.Mcp/                    (T4d.9) MCP server over the Insights API: aggregate memory segments for marketer agents
  Memorith.Connectors.Sitecore/    CDP REST client, Personalize contracts
  Memorith.Connectors.Sitecore.ExperienceEdge/  (T4d.3) catalog source over the Experience Edge GraphQL Delivery API
  Memorith.Connectors.OrderCloud/  (optional, retail)
  Memorith.Connectors.Catalog.Json/
tests/
  Memorith.Core.Tests/             xUnit
  Memorith.Connectors.Catalog.Json.Tests/  JSON catalog source on the synthetic samples/catalog fixture (+ local-only client feed check)
  Memorith.Connectors.Sitecore.ExperienceEdge.Tests/  Edge source against a stub Edge over HTTP (paging, relations, 429 backoff, errors)
  Memorith.IntegrationTests/       Testcontainers (Postgres; Valkey for the optional L2)
  Memorith.Admin.Tests/            bUnit component tests, dry-run guarantee tests
  Memorith.TestKit/                fakes (IChatClient, IEmbeddingGenerator, clock, in-memory candidate providers) and test data builders
  Memorith.Recommendations.Benchmarks/  BenchmarkDotNet runs of the engine without I/O (manual, not in CI)
  Memorith.Evaluation/             golden sets: extraction quality, offline recommendation metrics
deploy/
  helm/  compose/
samples/
  catalog/                         synthetic product feed (same shape as the first client feed; never real client data)
  catalog/travel/                  (T3c.4) synthetic destinations + hotels (no copied Skywings content)
  verticals/travel/                (T4d.4) appsettings.travel.json, personas/ (Anna), sitecore/ (CDP + Personalize setup), agent/ (act-6 prompt)
  verticals/retail/                (T4d.4) appsettings.retail.json (the synthetic perfume catalog), personas/
  head-integration/                (T4.3) Content SDK kit: server-side client, event forwarding, chat route, recommendations + "Why we suggest this" components
  personalize/                     Connection + programmable node examples (if T4.4 verifies the connection)
  marketplace-app/                 (future) Sitecore Marketplace app showing guest facts in the SitecoreAI portal
scripts/
  demo-reset.ps1                   (T4d.10) erase the demo guests through the erasure API (clears their memory* traits in CDP)
```

The Skywings site itself lives in its own repository, created from `Sitecore/sai-example-industry-verticals` ([ADR-0016](../adr/0016-travel-demo-skywings.md)).

---

## 16. Risks and open questions

| # | Item | Mitigation / next step |
|---|---|---|
| 1 | Sitecore Personalize Connection timeout and payload limits | Verify on the tenant in P4. The read path uses no LLM and has a cold-miss target of p95 < 150 ms |
| 2 | Sitecore CDP data extension limits (number of keys, value types) | Keep the trait set small and configurable. Verify in P4 |
| 3 | Source of consent (which CMP / where consent is recorded) | Decide before P2 goes to production. Until then the intake gate is a stub that trusts the caller's `consent.personalization` (§6.3); replace `IConsentProvider` before production |
| 4 | Product JSON format varies between clients | Resolved by a flexible schema with a per-tenant field map ([ADR-0014](../adr/0014-flexible-product-schema.md)). Still open: locale-specific feeds (the same SKU in several languages; the sample has `language`/`country` but only EN/AE), and a stock source (the sample has no stock field) |
| 5 | Extraction quality with gpt-5-nano | Golden test set in `tests/Memorith.Evaluation`; fall back to gpt-5-mini if needed. A first manual run (T2.4) showed the strict schema works and that injected instructions and a health remark were not extracted, but also near-duplicate facts from one sentence (merged by the batch dedupe only when subject, predicate and value agree) and wording copied from the prompt's examples: tune in T2.6. **T2.6 (2026-11-06):** on the 102-case golden set gpt-5-nano misses the recall bar (0.59–0.68) under both prompts, so `Extraction` runs gpt-5-mini with `extraction.v2` (P 0.84, R 0.90–0.94, F1 0.87–0.89; no sensitive or injection leak in two runs; example copying gone). Remaining weak spot: a gift recipient's tastes stored under a plain subject (the fact's text says "the shopper's wife prefers ...", the subject does not), which is most of the precision gap; the keyword guard also misses `surgery`, `hospital`, `injury`, `migraine`, `hearing aid` and `maternity`, which nano (and mini with v1) let through. Follow-ups in [the evaluation](../evaluation/extraction-2026-11-06.md) |
| 11 | Model calls inside an open transaction | Wolverine opens the handler's transaction before the extraction handler runs, so the model calls (seconds) hold an idle transaction and a pooled connection, but no row locks (the guest lock is taken only for the write cycle). Watch connection-pool use under load (P5); if it bites, split the handler into an untransacted extraction step and a transactional write step |
| 6 | Cold start for new guests | Popular, trending and category fallbacks; session-only behaviour aggregates |
| 7 | Share of returning visitors | Measure in P2/P4 to decide whether `OnReturn` extraction is worth turning on |
| 8 | Multi-site / multi-brand | `tenant_id` everywhere from day one |
| 9 | Data residency (EU) | Self-hosted Postgres; LLM provider region chosen via config (e.g. Azure OpenAI EU) |
| 12 | Vector candidates with many tenants in one HNSW index | pgvector filters by `tenant_id` after the index scan (`ef_search` 40 by default), so a small tenant among large ones can get fewer than the asked-for vector candidates; the other providers still fill the list. If it shows in P5: raise `hnsw.ef_search`, turn on pgvector ≥ 0.8 iterative scans, or partition the index per tenant |
| 13 | Session cache sliding TTL | HybridCache has no sliding expiry; the session cache renews an entry by rewriting it on a hit after `RefreshAfter` (§5.2). Cost: at most one L2 write per active list per `RefreshAfter` and pod. Watch `cache_entry` write volume at peak sessions (P5) |
| 10 | Product name "Memorith" | A web search found no conflicting product. A formal trademark and domain check is still needed before public use |
| 14 | A Personalize Data Systems connection cannot use `${guest.*}` in its URL, headers or body | The guest may not reach Memorith from a decision model. T4.4 verifies it first; the fallback is `memory*` traits in audiences plus the head's server-side read (§6, integration points). The demo relies on the fallback |
| 15 | Page builder audiences on data-extension keys | The SitecoreAI docs (checked 2026-12-03) document **custom conditions**: server-side JavaScript over the visitor profile, created by users with the User, Developer or Admin app role, with examples that read `guest.dataExtensions` (string and number comparisons) and `guest.sessions`. So a Page builder audience can test a `memory*` key once something writes it (risk #23). **Corrected 2026-12-09:** SitecoreAI conditions have no `guest` object, only `profile`; the `guest.*` examples are standalone Personalize's. So Page builder can't read data extensions; it reads `MEMORITH_TRAITS` events from `profile.sessions` (verified in spike S1, risk #25) or profile extensions from `profile.extensions`. Also from the docs: custom conditions don't run at the edge when mixed with non-edge conditions, and the feature is in a phased rollout |
| 16 | Sitecore Experience Edge limits (rate, page size, query complexity, token scope) | From the Experience Edge docs (checked 2026-12-03, T4d.3): 80 uncached requests per second on the Delivery API, then 429; at most 1,000 entities per request; a query complexity limit (documented as 250) that can only be seen when a query is rejected, computed differently on the Preview endpoint; Delivery `EQ` is exact while Preview tokenizes. The source pages 50 items at a time (configurable), backs off on 429 (honouring `Retry-After`) and fails the read on GraphQL errors. Not verified against a live tenant yet (the environment is installed since 2026-12-03; the manual sync is next): whether `_path` / `_templates` want ids with or without braces and dashes, the exact `jsonValue` shape of multilist and image fields, and whether 50 items with all fields stay under the complexity limit. The manual `sync-catalog --tenant travel` checks these and replaces the synthetic test responses with recorded ones |
| 17 | Cloud SDK sends events only in production builds (normal mode) | Rehearse on `npm run build && npm run next:start` or Vercel, never `npm run dev` |
| 18 | Skywings is on Content SDK 1.x (pages router, `middleware.ts`); Content SDK 2.0 moves to `proxy.ts` | Don't upgrade before the demo. The T4.3 kit targets 1.x and notes the 2.0 changes |
| 19 | Sensitive diets in a Gulf-region demo (halal, kosher) | The guard drops them as religion, by design; the demo script uses "vegetarian". The travel golden set asserts it (T3c.3) |
| 20 | Sitecore Search in the template points at a Sitecore-owned source | Not used in the demo; `/search` is avoided. Without the Search variables the template's build fails, so the demo's copy skips Search when it isn't configured (`isSearchEnabled`). Upstream's destination listing gets its cards only from Search, so T4d.6 adds a CMS-based listing variant |
| 21 | Demo latency: chat turn → fact → profile → re-ranked page | `Eager`, `MaxSignals = 1`; target ≤ 10 s to the inspector, measured in rehearsals (T4d.10). Pre-recorded fallbacks exist for every act |
| 22 | A fact rule silently does nothing (attribute renamed in the content) | Packs are validated at startup against the configured kinds and filterable attributes; the playground and the inspector show which rules fired |
| 23 | The demo organization has only the CDP and personalization **embedded in SitecoreAI** (found at install, 2026-12-03): no standalone CDP or Personalize app | Events work without credentials (Edge proxy). Sitecore's FAQ says embedded personalization includes no API access to Personalize, so Connections, decision models and triggered experiences (integration points 3 and 4, T4.4) are out on this tenant. **The embedded CDP has no Guest REST API** (2026-12-04): the client key and API token found on 2026-12-03 (labelled "CDP QA", EU) belong to the organization's former standalone CDP licence. They still authenticate on `/v2.1/guests`, but that store's newest guest dates from 2026-10-07, and the site's visitors (created through the Edge proxy) answer 404 there. The embedded CDP is written only through events and Profile import (profile extensions). **Corrected 2026-12-09:** a profile can be read back through a **headless personalization**: its API response template is server-side JavaScript over `profile`, and Edge's `POST /v1/personalize/v2/callFlows?siteId=<analytics identifier>` runs it for a browser id with only the context id (no CDP credentials; about 0.8 s from a server; `siteId=default` answers 404). It returns whatever the template builds, so each read needs a template made for it in the SitecoreAI UI. The demo's Live has two: `memorith_traits` (the latest `MEMORITH_TRAITS` snapshot; `cdp-check --read`, used to check what T4.2 wrote) and Skywings' `visitor_inspector` (profile, identifiers, sessions and events by type and name, affinities; the SE Inspect panel, Skywings task S5). So guest data extensions are out for the demo; the `event` sink carries the `memory*` traits, and spike S1 confirmed that a Page builder custom condition reads them (ADR-0018). The `dataExtension` sink and the T4.1 REST client stay for standalone CDP tenants |
| 24 | Sitecore CDP Guest REST API limits (checked 2026-12-03 in the v2.1 OpenAPI document, T4.1) | Keys must be alphanumeric camelCase, so the planned `memory_*` keys became `memory*` (`memoryTravelParty`, ADR-0017); keys are unique across a guest's extensions; at most 100 keys per extension and six extensions per guest; flat values only, so a top-N list is a delimited string or numbered keys (T4.2). No rate limit is documented: the client limits itself (`Cdp:RequestsPerSecond`) and retries 429 with `Retry-After`. The region must match the tenant (EU for the demo; another region answers 401). On a standalone CDP an anonymous guest may appear on the REST API only later, so the `dataExtension` sink treats a missing guest as "try later", not as an error. (The guests that were not found on 2026-12-03 belonged to the embedded CDP, which this API doesn't reach: risk #23) |
| 25 | Writing to the CDP embedded in SitecoreAI (SitecoreAI docs, checked 2026-12-04) | Custom events: `ext` holds at most 50 flat attributes; whether a Page builder custom condition sees a custom event's `ext` is not documented. Profile import: profile extensions are defined in the UI (Profile schema, published; not backfilled); records are matched by `identifiers[{provider,id}]` against an identity rule, so anonymous visitors can't be written; one batch queued or running per environment (else 429), asynchronous, no stated latency; objects deep-merged, `null` deletes a field. Memorith keeps emails only as hashes, so the identity rule must use another provider (a demo account id). Affinities are scored only from views of tagged pages; there is no API to push them. Audiences refresh every 6 hours by default, so the demo uses custom conditions, not audiences. Reading a profile back: through a headless personalization run by Edge `callFlows` (2026-12-09, risk #23); the template sees `profile.sessions` with the events' `customData`, `profile.traits.affinities`, and should see `profile.extensions` (not tested yet). Skywings' `visitor_inspector` shows that a `MEMORITH_TRAITS` event arrived (type, name, time) but not its values, so checking what the CdpSync `event` sink wrote uses its own template, `memorith_traits` ([`samples/verticals/travel/sitecore/personalizations/memory-traits.js`](../../samples/verticals/travel/sitecore/personalizations/memory-traits.js), on Live since 2026-12-09; T4.2's live check read the worker's snapshots through it, about 13 s after Edge accepted them). **Identities (2026-12-09, Skywings S5):** identity resolution needs an identity rule per provider in SitecoreAI (the demo tenant has `email` and `membershipId`); with one, a visitor is identified within about 20 s, and an identity sent before its rule existed is never resolved later, so a Memorith provider (for profile import) needs its rule first. An IDENTITY event whose `street` is an array (as Cloud SDK types it) gets HTTP 500 and is dropped whole: send a string. **Spike S1 (2026-12-04):** a server-sent `MEMORITH_TRAITS` event appeared on the visitor's profile at once, with `ext` stored as `customData.ext`, and a Page builder custom condition over `profile.sessions` selected the variant. The import key and endpoint (`…/op/{id}/cdp`, from Performance › Settings › Profile import) answer `GET /v1/batches`. Sitecore's example batches take about a minute to process; `operationType=DELETE` hard-deletes profiles by identifier (usable for the demo reset). `traits.profile` and `traits.session` on the profile are not documented for SitecoreAI and have no write route. **Decided 2026-12-09 (ADR-0018):** the `event` sink is the demo's route; profile import is not built. Still to check in rehearsals: whether a condition sees every session of a returning visitor. If it sees only recent ones, an old `MEMORITH_TRAITS` snapshot could drop out of view (fix: re-send the snapshot on the guest's next session) |
| 26 | The Cloud SDK browser id can change on a visitor's first page (found by the Skywings repository, 2026-12-09) | The page is cached without the cookie, so Cloud SDK creates an id; the personalize middleware then creates a second one on the first `_next/data` request and overwrites the cookie. A first view can land on another id, so on another Memorith guest and another CDP profile. The head reads the id when it sends each event and never caches it (Skywings S1, the T4.3 kit). The CDP Sync Worker's `event` sink targets the guest's **latest** `browser_id` link, so traits reach the id the visitor keeps; the orphaned first view costs at most one VIEW of history. Check in rehearsals (T4d.10) that a fresh visitor's chat and views land on one guest |
| 27 | Ask puts the whole catalog in the prompt (T4d.11) | Fine for the demo: Skywings' 58 items are about 30,000 characters (~8,000 tokens, about $0.003 per uncached question on gpt-5-mini). A catalog past `Ask:MaxItems` or `Ask:MaxCatalogChars` is cut after the items in catalog order, with a warning log and the `memorith.ask.catalog_truncated` span tag, so answers then miss items silently. A retail catalog of thousands of products needs a retrieval step first (the question's embedding against `product_embedding`), not built yet. The model may cite an item that doesn't support its claim; only unknown item numbers are caught. Check sample answers in rehearsals (T4d.10) |
| 28 | Erasure leaves some copies to expire rather than deleting them (T5.1) | Session cache entries in Valkey and in each process's L1 can't be found by guest (their keys hold a profile hash); they are unreachable once the guest's identities are gone and expire with their TTL (`Recommendation:Session`). Wolverine keeps handled message bodies for a while (ids only, by design). In CDP, the clearing event is the latest snapshot, but older `MEMORITH_TRAITS` events stay in the profile's history (ADR-0018), and the event goes only to the browser ids Memorith still knows; deleting the CDP profile itself is a separate step: Profile import `DELETE` (identified profiles only, not built). The embedded CDP has no other API for it, so the demo reset (T4d.10) gives each tab a new browser id instead. A CDP outage longer than `Erasure:Cdp` allows leaves `cdp = failed` on the request for an operator |
| 29 | Memory insights are only as old as the recorder (T4d.9) | `trait_membership` starts empty: counts "a week ago" exist only for memory recorded a week ago. `backfill-insights` dates a guest's current segments from their last memory change, an estimate that can't recover segments the guest has since left. Aggregate-based traits change on behaviour events, which publish `MemoryChanged` too, so their segments move as the CDP traits do. Closed rows are kept until retention (T5.2) prunes them. For the demo's act 6, the segment has to grow during the rehearsal week from real sessions (synthetic guests don't count), or with a lower `Insights:MinGroupSize` for the demo tenant |
