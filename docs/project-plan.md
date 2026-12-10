# Memorith for Sitecore: Project Plan

| | |
|---|---|
| Status | **Draft for review** |
| Date | 2026-11-05; updated 2026-11-25 (vertical packs, travel demo) |
| Assumed team | 2 .NET developers, plus part-time Sitecore/front-end support for P4 |

Effort figures are rough estimates in team-weeks. They will be refined after architecture sign-off.

**Business-neutral, demo on travel (updated 2026-11-25).**
- Memorith works for any kind of SitecoreAI site. Everything specific to a business vertical sits in a **vertical pack**: configuration plus one prompt fragment ([ADR-0015](adr/0015-vertical-packs.md)).
- The built-in packs are `retail` (the original e-commerce design) and `travel`.
- The demo runs on the SitecoreAI **Skywings** travel site ([ADR-0016](adr/0016-travel-demo-skywings.md), [demo document](demo/travel-skywings.md)), so Sitecore OrderCloud is no longer on the critical path.

## Roadmap

| Phase | Name | Effort | Depends on |
|---|---|---|---|
| P0 | Foundations | 1 wk | Architecture approval |
| P1 | Catalog | 1 wk | P0, a sample catalog feed |
| P2 | Memory core | 3 wk | P0 |
| P3 | Recommendations | 2 wk | P1, P2 |
| P3b | Admin panel | 2 wk | P3 |
| **P3c** | **Vertical packs** | **1.5 wk** | P2, P3 |
| P4 | Sitecore integration | 2 wk | P3; for the demo organization's embedded CDP, events through the Edge proxy (no Guest REST API, no Personalize API) |
| **P4d** | **Travel demo (Skywings)** | **2–3 wk** (plus part-time Sitecore / front-end) | P3c, P4, a SitecoreAI non-production environment |
| P5 | Production hardening | 2 wk | P4 (the erasure flow is needed earlier, by P4d) |
| P6 | Sitecore OrderCloud connector (**optional, retail pack**) | 1–2 wk | P1; not needed for the demo |
| P7 | Sitecore Marketplace app (future) | 1–2 wk | P3b, Marketplace access |
| | **Total (P0–P5, P3c, P4d)** | **~17–19 wk** | |

### Critical path to the demo
1. T3c.1–T3c.5 (packs, `extraction.v3`, travel golden set, item kinds, fact rules), in parallel with T4d.1 (install Skywings) and T4d.2 (content changes).
2. T4.1 / T4.2 (CDP client; trait sync through the sink the embedded CDP supports, after spike S1) and T4d.3 (Experience Edge catalog source).
3. T4d.4 (travel configuration and scenario test), T4d.5 (assistant endpoint), T4.3 (head integration kit), T4.5 (identity merge).
4. T4d.6 (Skywings wiring), T4d.7 (Memory Inspector), T4d.8 (CDP / Personalize setup), T4d.9 (insights and MCP).
5. T5.1 (erasure, used by the reset script; done 2026-12-11), then T4d.10 (demo operations and rehearsals).

---

## P0: Foundations
**Deliverables**
- A solution skeleton as laid out in [solution-architecture.md §15](architecture/solution-architecture.md#15-solution-layout-proposed).
- An Aspire AppHost running Postgres + pgvector, the API and the workers. Valkey is an optional resource, off by default.
- ServiceDefaults (OpenTelemetry, health checks, resilience).
- An EF Core model with migrations for the core tables, Wolverine wired up with the Postgres transport, and HybridCache with the Postgres UNLOGGED L2.
- CI: build, tests, the license scan from [ADR-0008](adr/0008-license-guardrail.md), and a container build.
- A developer README.

**Exit criterion:** `dotnet run --project src/Memorith.AppHost` starts the whole stack on the Windows dev machine, and `/health/ready` is green.

## P1: Catalog
**Deliverables**
- `ICatalogSource` and `JsonFileCatalogSource`.
- The canonical catalog-item mapping (`Product` in code: a product, destination, hotel or offer, depending on the pack).
- Optional `IProductContentSource` for Sitecore Content Hub.
- Building the embedding text, embedding through the `Embedding` role, and the `product_embedding` HNSW index.
- Incremental re-embedding by content hash, and the `CatalogChanged` message.

**Exit criterion:** the full JSON catalog is imported. Semantic item search through an internal endpoint returns relevant items for 20 hand-written queries.

## P2: Memory core
**Deliverables**
- `POST /v1/events` (idempotent, batched), the consent gate and identity links.
- Ingestion Worker: signals, decayed behaviour aggregates, and per-guest extraction batches.
- Extraction Worker: the `Extraction` prompt and JSON schema, the sensitive-category filter, and the write cycle (ADD / UPDATE / DELETE / no change) with `fact_audit`.
- Memory API: list, add, search and delete facts.
- `tests/Memorith.Evaluation`: a golden set of about 100 transcripts and event histories with expected facts, used to choose the cheapest model that passes (gpt-5-nano first, then gpt-5-mini). Includes the pre-filter for text with nothing worth remembering, and the `Eager` / `OnReturn` extraction modes.

Also includes a first, read-only version of the admin guest explorer (facts and provenance), used in the phase demo.

**Exit criterion:** the extraction golden set reaches agreed precision and recall (proposed ≥ 0.85 / ≥ 0.75). The extraction cost per 1,000 guests is measured and documented.

## P3: Recommendations
**Deliverables**
- `Memorith.Core.Recommendations` engine: candidate retrieval (vector, co-purchase, category), hard filters, scoring, and template explanations.
- Recommendation Builder: `guest_profile` update on `MemoryChanged`, and session warm-up on `SessionStarted` into the session cache with a sliding TTL ([ADR-0011](adr/0011-lazy-session-recommendations.md)).
- `GET /v1/recommendations/{guestRef}`: L1/L2 cache, inline compute on a miss, live stock/price filters (when the pack maps those fields), popular/category fallback.
- Optional per-slot `Rerank` role (off by default), plus batch recommendations for a segment for offline channels.
- Offline evaluation: precision@k and NDCG@k on held-out conversions (orders, bookings), compared with a "popular in category" baseline. A vertical without conversion history (the travel demo) is checked with scripted personas instead.

**Exit criterion:** beats the baseline offline. Endpoint p95 < 100 ms warm and < 150 ms on a cold miss, locally under k6 load.

## P3b: Admin panel
**Deliverables**
- `Memorith.Admin` Blazor Web App with ASP.NET Core Identity sign-in (local accounts in the `admin_identity` schema of the existing Postgres, optional two-factor sign-in, first-admin seeding). See [ADR-0012](adr/0012-blazor-admin-panel.md) and [ADR-0013](adr/0013-admin-authentication.md).
- Roles `Viewer` / `Editor` / `PrivacyOfficer` / `Admin`, PII masking, and `admin_access_log`.
- Guest explorer (complete), recommendation playground with score breakdown and side-by-side comparison, extraction playground with model comparison, personas, and ops overview.
- Dry-run guarantee tests: no writes except the access log, no messages, no cache writes, no CDP sync.

**Exit criterion:** an Editor can find a guest, inspect facts and provenance, and compare two playground configurations; every access is logged; a Viewer sees PII masked.

## P3c: Vertical packs
**Deliverables** ([ADR-0015](adr/0015-vertical-packs.md))
- **The vertical-pack model:** domain prompt fragment, predicate vocabulary with semantics, policy for facts about other people, pre-filter phrases, item kinds, event aliases, fact rules, explanation texts and the CDP trait map. Selected per tenant. Built-in `retail` (today's behaviour) and `travel`; custom packs from a folder.
- **`extraction.v3`:** a generic template plus a pack fragment, and the fact field `about` (self / companion / other).
- **Golden sets:** a travel golden set and hold-out set, next to the retail ones.
- **Item kinds** with per-kind field maps, kind-scoped slots and a context relation (hotels of a destination).
- **Fact rules:** fact-conditional require / exclude / boost on item attributes, with explanations.

**Exit criterion:**
- With the `retail` pack every existing test passes unchanged, and the retail golden set meets the T2.8 targets.
- The travel golden set reaches precision and recall ≥ 0.85.
- The travel persona test produces the expected rankings and explanations for the demo's acts 2–5.
- Switching a tenant between packs is configuration only.

## P4: Sitecore integration
**Deliverables**
- `samples/head-integration`: an integration kit for a Content SDK (Next.js) head. It includes a server-side Memorith client and middleware that forwards Cloud SDK events with the item id and reads facts and recommendations. It also has the chat route proxy and a "Why we suggest this" component.
- CDP Sync Worker: projects a configurable trait map to `memory*` keys and writes them through a trait sink (guest data extensions on a standalone CDP; custom events or profile import on the CDP embedded in SitecoreAI), removes keys whose facts were deleted, with retry and backoff.
- A Sitecore Personalize Connection plus a decision model, **once it is verified** that a connection can carry the guest (a Data Systems connection cannot use `${guest.*}`). Otherwise, audiences on `memory*` traits are the documented path. Needs standalone Personalize: with only the personalization embedded in SitecoreAI (the demo organization), this part is documented but not run.
- IDENTITY handling and the guest merge.
- CDP batch export backfill job.
- Optional: a transaction webhook (Sitecore OrderCloud first) for retail sites.

**Exit criterion:** CDP shows a visitor's `memory*` traits, which update and disappear with the facts. A Personalize or Page builder audience built on them selects a variant. The head kit builds and renders recommendations from a running Memorith.

## P4d: Travel demo (Skywings)
**Deliverables** ([ADR-0016](adr/0016-travel-demo-skywings.md), [demo document](demo/travel-skywings.md))
- **Skywings installed** on a non-production SitecoreAI environment and Vercel, following the runbook, with the content changes: flights from DXB, direct flights, hotel suitability fields, 8–10 destinations.
- **The Experience Edge catalog source** (destinations and hotels) and the travel tenant configuration.
- **The assistant endpoint** (`POST /v1/assistant/{guestRef}/turns`) behind the site's consultant chat.
- **Skywings wiring:** ranked destinations and hotels, the "Why we suggest this" block, VIEW forwarding, and a demo login that sends IDENTITY.
- **The Memory Inspector:** a live view of the Admin guest explorer.
- **CDP / Personalize setup:** `memory*` audience (a Page builder custom condition) and a Page builder variant, by the route T4d.8 settles for the embedded CDP.
- **Memory insights endpoint and Memorith MCP server** for the marketer-agent act.
- **Demo operations:** reset script, two-guest split screen, rehearsal checklist, pre-recorded fallbacks.

**Exit criterion:** the six acts in the [demo document](demo/travel-skywings.md) run end to end twice in a row after a reset, with chat-turn-to-fact under 10 s.

## P5: Production hardening
**Deliverables**
- The GDPR erasure flow, including CDP, plus retention jobs.
- Webhook signature verification, API key scopes and rate limiting.
- A Helm chart (`deploy/helm`): HPA for the API, KEDA for the workers, configuration for RabbitMQ / Azure Service Bus, and optional Valkey as L2.
- A Docker Compose bundle.
- OpenTelemetry dashboards and alerts.
- k6 load tests against the quality targets, run with both the Postgres and the Valkey L2, to confirm when Valkey is worth turning on.
- LLM cost dashboards (tokens and $ by role and tenant) and budget-guard alerts.
- Runbooks.

**Exit criterion:** load tests meet the targets in [solution-architecture.md §1](architecture/solution-architecture.md#quality-targets-to-be-validated-by-load-tests-in-phase-p5). An erasure is verified end to end. The Helm install runs on a test cluster.

## P6: Sitecore OrderCloud connector (optional, retail pack)
Not needed for the travel demo. It is kept for retail clients on Sitecore OrderCloud.

**Deliverables**
- `OrderCloudCatalogSource` using the Sitecore OrderCloud .NET SDK (Products, PriceSchedules, Inventory), with incremental sync and webhooks for product changes.
- The Sitecore OrderCloud user ID as an identity link.

**Exit criterion:** switching the catalog source from JSON to Sitecore OrderCloud is a configuration change, and recommendations stay consistent.

---

## P7 (future): Sitecore Marketplace app
**Deliverables**
- A Next.js app built with the Sitecore Marketplace SDK that shows a guest's facts inside the SitecoreAI portal.
- A read-only `GET /admin/v1/guests/{guestRef}` endpoint, with app credentials scoped per tenant and access logging.

**Exit criterion:** a marketer opens a guest in the SitecoreAI portal and sees their Memorith facts and traits.

---

## Needed from the client / team

| Item | Needed by |
|---|---|
| Sample product JSON (a few products, including Sitecore Content Hub fields) (done) | P1 |
| OpenAI API key for dev (already available) | P1 |
| Consent source decision (CMP / where consent is stored) | P2 |
| A SitecoreAI non-production environment and Cloud Portal admin rights (done 2026-12-03: Skywings is installed, the head is on Vercel) | P4, P4d |
| Sitecore CDP access. The embedded CDP has no Guest REST API: the "CDP QA" credentials found 2026-12-03 belong to a former standalone licence and don't see the site's visitors (2026-12-04). The demo writes traits through events (no credentials) or Profile import (an import API key from the SitecoreAI UI); see the [demo document](demo/travel-skywings.md#what-the-embedded-cdp-and-personalization-mean-for-memorith). Personalize API credentials don't exist with embedded personalization, so the Connection sample is documented, not run (a client's standalone tenant serves a recorded video) | P4, P4d |
| A Vercel project for the Skywings head (done: https://sitecore-memory-demo-nine.vercel.app) | P4d |
| Sitecore Marketer MCP access for the demo account | P4d (act 6) |
| Sitecore OrderCloud sandbox marketplace and API client | P6 only (optional) |
| Target hosting for the first non-local environment (Azure, AWS or on-prem) | P5 |

## Approach
- Each phase ends with a demo and a short review against its exit criterion.
- ADRs are updated whenever a decision changes. New decisions get new ADRs.
- Implementation starts only after this plan and the [solution architecture](architecture/solution-architecture.md) are approved.
