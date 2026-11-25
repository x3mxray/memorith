# Memorith for Sitecore: Documentation

Memorith is a self-hosted, permissively licensed memory service for SitecoreAI sites, whatever the business. It works along the lines of Weaviate Engram. It learns durable facts about each visitor from their behaviour and conversations, and uses them to recommend items: products on a retail site, destinations and hotels on a travel site. Everything vertical-specific is configuration, a **vertical pack** ([ADR-0015](adr/0015-vertical-packs.md)). It integrates with Sitecore CDP, Sitecore Personalize, Sitecore Experience Edge and Sitecore Content Hub, and optionally with Sitecore OrderCloud.

**Status:**
- Architecture draft rev. 4; implementation through P3 is largely done.
- The demo runs on the SitecoreAI **Skywings** travel site ([demo document](demo/travel-skywings.md)).

## In one minute
- **Signals in:**
  - the SitecoreAI head forwards Cloud SDK events;
  - the site's chat goes through Memorith's assistant endpoint;
  - CDP batch exports provide backfill;
  - optional transaction webhooks (Sitecore OrderCloud for retail) report conversions.
- **Memory:**
  - Behaviour becomes decayed affinities, with no LLM involved.
  - Text goes through cheap-LLM fact extraction (the prompt's domain part comes from the pack), followed by a write cycle (ADD / UPDATE / DELETE / no change) that keeps facts versioned over time.
  - Facts can be about the visitor or a companion ("my husband is vegetarian").
  - An optional *on-return* mode skips extraction for one-time anonymous visitors.
- **Recommendations:**
  - **Lazy and session-scoped.** Each guest keeps only a small profile (about 1 KB). Lists are computed when a session starts or on the first request (≈ 20–60 ms, no LLM) and cached only while the session lasts. Nothing is computed for guests who don't return.
  - **Fact rules** from the pack turn facts into filters and boosts on item attributes ("travelling with kids" → family-friendly hotels).
- **Sitecore:**
  - Memory traits (`memory_*`) are written to Sitecore CDP guest data extensions, where marketers use them in segments, Personalize audiences and Page builder variants.
  - The head reads recommendations server-side.
  - A Sitecore Personalize Connection is supported once it is verified that it can carry the guest.
- **Stack:** .NET 10, .NET Aspire, PostgreSQL + pgvector (also the default cache and message transport), HybridCache with optional Valkey, Wolverine, Microsoft.Extensions.AI (OpenAI gpt-5-mini / gpt-5-nano today, swappable).
- **Admin panel:**
  - A Blazor app for staff, with a guest explorer (facts, history, provenance, CDP traits) and its live **Memory Inspector**.
  - A recommendation playground and an extraction playground (dry runs on real guests, plus test personas), and an ops overview.
  - Sign-in by username and password, with accounts stored in the existing Postgres.
  - A Sitecore Marketplace app is planned for later.
- **Runs on:** local Windows (`dotnet run` on the AppHost, with only Postgres in Docker), Docker Compose or Kubernetes (Helm).

## Documents
| Document | Contents |
|---|---|
| [Solution architecture](architecture/solution-architecture.md) | Goals, components, vertical packs, memory model, data model, recommendations, integrations, API, deployment, scalability, privacy, risks |
| [Travel demo (Skywings)](demo/travel-skywings.md) | The demo scenario (six acts), integration points, the Skywings content model, the installation runbook and the site changes. Original notes: [ai-memory-demo-context.md](ai-memory-demo-context.md) |
| [LLM & recommendation cost analysis](llm-cost-analysis.md) | Model price comparison, monthly cost scenarios (100k / 1M / 3M guests), vertical sensitivity, and the reasoning behind lazy recommendations |
| [Implementation plan for agents](implementation/agent-plan.md) | Step-by-step tasks (T0.1–T7.2, including P3c vertical packs and P4d travel demo) with dependencies, acceptance checks, blockers and parallel groups |
| [Project plan](project-plan.md) | Phases P0–P7, deliverables, exit criteria, effort, dependencies, the critical path to the demo |
| [ADRs](adr/) | One record per key decision (0001–0016; 0009 is superseded by 0011) |

## Diagrams
Open these in a browser. Their sources are in [`diagrams/src/`](diagrams/src/), and they are rendered with the archify skill.

**High level**
| | |
|---|---|
| [01 System context](diagrams/01-system-context.html) | Memorith and the Sitecore and LLM systems around it |
| [02 Containers](diagrams/02-containers.html) | API, workers, stores, session cache, broker |
| [03 Deployment](diagrams/03-deployment.html) | Kubernetes topology, plus local Windows and Docker Compose variants |
| [04 Admin panel](diagrams/04-admin-panel.html) | Admin modules, shared engines, identity storage, access log, future Marketplace app |

**Low level**
| | |
|---|---|
| [10 Event ingestion](diagrams/10-event-ingestion-dataflow.html) | From signal sources to aggregates, facts and downstream consumers |
| [11 Fact extraction](diagrams/11-fact-extraction-sequence.html) | LLM extraction and the ADD / UPDATE / DELETE / no-change write cycle |
| [12 Recommendation profile & warm-up](diagrams/12-recommendation-build-sequence.html) | Profile update on memory change; list warm-up on session start |
| [13 Personalize decision](diagrams/13-personalize-decision-sequence.html) | The head's server-side read, the CDP-trait audience path, and the Personalize Connection (to be verified) |
| [14 CDP sync](diagrams/14-cdp-sync-sequence.html) | Turning facts into `memory_*` traits through the pack's trait map, then the data-extension upsert |
| [15 Identity merge](diagrams/15-identity-merge-sequence.html) | Merging an anonymous guest into a known guest |
| [16 Memory fact lifecycle](diagrams/16-memory-fact-lifecycle-state.html) | Fact states, from candidate to erased |
| [17 Catalog sync](diagrams/17-catalog-sync-dataflow.html) | JSON / Sitecore Experience Edge / Sitecore OrderCloud (optional) plus Sitecore Content Hub, through to the item index |
| [18 GDPR erasure](diagrams/18-gdpr-erasure-sequence.html) | Erasure cascade, including CDP |
| [19 Playground dry run](diagrams/19-playground-dry-run-sequence.html) | Testing recommendations for a real guest without side effects |

## Glossary
| Term | Meaning |
|---|---|
| **Guest** | A site visitor (a shopper, a traveller), anonymous or known. Maps to a CDP guest |
| **Item** | Anything recommendable: a product, destination, hotel or offer. In code and in the database it is still called `product`, with the identifier `sku` |
| **Item kind** | The type of an item within a catalog (`product`; `destination`, `hotel`). Each kind can have its own field map |
| **Conversion** | An order or a booking (signal kind `ORDER` in every pack) |
| **Vertical pack** | The configuration of one business vertical (`retail`, `travel`, ...): prompt fragment, predicates, item kinds, fact rules, event aliases, explanation texts, CDP trait map |
| **Signal** | A raw input event: a view, add-to-cart or shortlist, conversion, search, chat turn or review |
| **Fact** | An atomic, typed and time-ranged statement about a guest (or a companion: `about`), with confidence and provenance |
| **Fact rule** | A pack rule that turns a fact into a filter or boost on item attributes, with an explanation |
| **Aggregate** | A decayed behaviour score, e.g. a brand or category affinity |
| **Guest profile** | A compact summary of the guest used for recommendations: a profile embedding plus filters (exclusions, budget, already had, fired fact rules). The only per-guest recommendation state kept long-term |
| **Trait** | A fact projected into a CDP data-extension key (`memory_*`, prefix configurable) |
| **Slot** | A placement that has its own recommendations. Retail: `home`, `pdp`, `cart`, `email`. Travel: `home-destinations`, `destination-hotels`, `deals` |
| **Session list** | Recommendations computed for one guest and slot during a live session, cached with a sliding TTL |
| **Role** | A named LLM job (`Extraction`, `Consolidation`, `Rerank`, `Embedding`, `Playground`, `Assistant`) mapped to a provider and model |
| **Persona** | A synthetic test guest used in the admin playgrounds and scenario tests; never synced to CDP |
| **Dry run** | A playground run on a real guest that writes nothing except the admin access log |
| **Memory Inspector** | The live, read-only view of one guest's facts in the Admin panel, shown next to the site in the demo |
