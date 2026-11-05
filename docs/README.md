# Memorith for Sitecore: Documentation

Memorith is a self-hosted, permissively licensed memory service for Sitecore e-commerce. It works along the lines of Weaviate Engram. It learns durable facts about each shopper from their behaviour and conversations, and uses them to recommend products. It integrates with Sitecore CDP, Sitecore Personalize, Sitecore OrderCloud and Sitecore Content Hub.

**Status:** architecture draft for review (rev. 3). No implementation yet.

## In one minute
- **Signals in:** the SitecoreAI head forwards Cloud SDK events, Sitecore OrderCloud sends order webhooks, CDP batch exports provide backfill, and assistant chats are ingested.
- **Memory:** behaviour becomes decayed affinities, with no LLM involved. Text goes through cheap-LLM fact extraction, followed by a write cycle (ADD / UPDATE / DELETE / no change) that keeps facts versioned over time. An optional *on-return* mode skips extraction for one-time anonymous visitors.
- **Recommendations:** **lazy and session-scoped**. Each guest keeps only a small profile (about 1 KB). Lists are computed when a session starts or on the first request (≈ 20–60 ms, no LLM) and cached only while the session lasts. Nothing is computed for guests who don't return.
- **Sitecore:** Sitecore Personalize decision models call the Recommendations API through a Connection. Memory traits are written to Sitecore CDP guest data extensions, where marketers can use them for segments.
- **Stack:** .NET 10, .NET Aspire, PostgreSQL + pgvector (also the default cache and message transport), HybridCache with optional Valkey, Wolverine, Microsoft.Extensions.AI (OpenAI gpt-5-nano today, swappable).
- **Admin panel:** a Blazor app for staff. It has a guest explorer (facts, history, provenance, CDP traits), a recommendation playground and an extraction playground (dry runs on real guests, plus test personas), and an ops overview. Sign-in is by username and password, with accounts stored in the existing Postgres. A Sitecore Marketplace app is planned for later.
- **Runs on:** local Windows (`dotnet run` on the AppHost, with only Postgres in Docker), Docker Compose or Kubernetes (Helm).

## Documents
| Document | Contents |
|---|---|
| [Solution architecture](architecture/solution-architecture.md) | Goals, components, memory model, data model, recommendations, integrations, API, deployment, scalability, privacy, risks |
| [LLM & recommendation cost analysis](llm-cost-analysis.md) | Model price comparison, monthly cost scenarios (100k / 1M / 3M guests), and the reasoning behind lazy recommendations |
| [Implementation plan for agents](implementation/agent-plan.md) | Step-by-step tasks (T0.1–T7.2) with dependencies, acceptance checks, blockers and parallel groups |
| [Project plan](project-plan.md) | Phases P0–P6, deliverables, exit criteria, effort, dependencies |
| [ADRs](adr/) | One record per key decision (0001–0014; 0009 is superseded by 0011) |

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
| [13 Personalize decision](diagrams/13-personalize-decision-sequence.html) | Read path through a Sitecore Personalize Connection, including the cache miss |
| [14 CDP sync](diagrams/14-cdp-sync-sequence.html) | Turning facts into traits, then the data-extension upsert |
| [15 Identity merge](diagrams/15-identity-merge-sequence.html) | Merging an anonymous guest into a known guest |
| [16 Memory fact lifecycle](diagrams/16-memory-fact-lifecycle-state.html) | Fact states, from candidate to erased |
| [17 Catalog sync](diagrams/17-catalog-sync-dataflow.html) | JSON / Sitecore OrderCloud plus Sitecore Content Hub, through to the product index |
| [18 GDPR erasure](diagrams/18-gdpr-erasure-sequence.html) | Erasure cascade, including CDP |
| [19 Playground dry run](diagrams/19-playground-dry-run-sequence.html) | Testing recommendations for a real guest without side effects |

## Glossary
| Term | Meaning |
|---|---|
| **Guest** | A shopper, anonymous or known. Maps to a CDP guest |
| **Signal** | A raw input event: a view, add-to-cart, order, search, chat turn or review |
| **Fact** | An atomic, typed and time-ranged statement about a guest, with confidence and provenance |
| **Aggregate** | A decayed behaviour score, e.g. a brand or category affinity |
| **Guest profile** | A compact summary of the guest used for recommendations: a profile embedding plus filters (sizes, exclusions, budget). The only per-guest recommendation state kept long-term |
| **Trait** | A fact projected into a CDP data-extension key (`sm_*`) |
| **Slot** | A placement that has its own recommendations: `home`, `pdp`, `cart`, `email` |
| **Session list** | Recommendations computed for one guest and slot during a live session, cached with a sliding TTL |
| **Role** | A named LLM job (`Extraction`, `Consolidation`, `Rerank`, `Embedding`, `Playground`) mapped to a provider and model |
| **Persona** | A synthetic test guest used in the admin playgrounds; never synced to CDP |
| **Dry run** | A playground run on a real guest that writes nothing except the admin access log |
