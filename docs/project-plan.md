# Memorith for Sitecore: Project Plan

| | |
|---|---|
| Status | **Draft for review** |
| Date | 2026-11-05 |
| Assumed team | 2 .NET developers, plus part-time Sitecore/front-end support for P4 |

Effort figures are rough estimates in team-weeks. They will be refined after architecture sign-off and once the product JSON sample has been reviewed.

## Roadmap

| Phase | Name | Effort | Depends on |
|---|---|---|---|
| P0 | Foundations | 1 wk | Architecture approval |
| P1 | Catalog | 1 wk | P0, sample product JSON |
| P2 | Memory core | 3 wk | P0 |
| P3 | Recommendations | 2 wk | P1, P2 |
| P3b | Admin panel | 2 wk | P3 |
| P4 | Sitecore integration | 2 wk | P3, CDP/Personalize sandbox access |
| P5 | Production hardening | 2 wk | P4 |
| P6 | Sitecore OrderCloud connector | 1–2 wk | P1 (can run in parallel with P4/P5) |
| P7 | Sitecore Marketplace app (future) | 1–2 wk | P3b, Marketplace access |
| | **Total (P0–P6)** | **~14–15 wk** | |

---

## P0: Foundations
**Deliverables**
- A solution skeleton as laid out in [solution-architecture.md §15](architecture/solution-architecture.md#15-solution-layout-proposed).
- An Aspire AppHost running Postgres + pgvector, the API and the workers. Valkey is an optional resource, off by default.
- ServiceDefaults (OpenTelemetry, health checks, resilience).
- An EF Core model with migrations for the core tables, Wolverine wired up with the Postgres transport, and HybridCache with the Postgres UNLOGGED L2.
- CI: build, tests, the license scan from [ADR-0008](adr/0008-license-guardrail.md), and a container build.
- `CLAUDE.md` and a developer README.

**Exit criterion:** `dotnet run --project src/Memorith.AppHost` starts the whole stack on the Windows dev machine, and `/health/ready` is green.

## P1: Catalog
**Deliverables**
- `ICatalogSource` and `JsonFileCatalogSource`.
- The canonical `Product` mapping.
- Optional `IProductContentSource` for Sitecore Content Hub.
- Building the embedding text, embedding through the `Embedding` role, and the `product_embedding` HNSW index.
- Incremental re-embedding by content hash, and the `CatalogChanged` message.

**Exit criterion:** the full JSON catalog is imported. Semantic product search through an internal endpoint returns relevant items for 20 hand-written queries.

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
- `GET /v1/recommendations/{guestRef}`: L1/L2 cache, inline compute on a miss, live stock/price filters, popular/category fallback.
- Optional per-slot `Rerank` role (off by default), plus batch recommendations for a segment for offline channels.
- Offline evaluation: precision@k and NDCG@k on held-out orders, compared with a "popular in category" baseline.

**Exit criterion:** beats the baseline offline. Endpoint p95 < 100 ms warm and < 150 ms on a cold miss, locally under k6 load.

## P3b: Admin panel
**Deliverables**
- `Memorith.Admin` Blazor Web App with ASP.NET Core Identity sign-in (local accounts in the `admin_identity` schema of the existing Postgres, optional two-factor sign-in, first-admin seeding). See [ADR-0012](adr/0012-blazor-admin-panel.md) and [ADR-0013](adr/0013-admin-authentication.md).
- Roles `Viewer` / `Editor` / `PrivacyOfficer` / `Admin`, PII masking, and `admin_access_log`.
- Guest explorer (complete), recommendation playground with score breakdown and side-by-side comparison, extraction playground with model comparison, personas, and ops overview.
- Dry-run guarantee tests: no writes except the access log, no messages, no cache writes, no CDP sync.

**Exit criterion:** an Editor can find a guest, inspect facts and provenance, and compare two playground configurations; every access is logged; a Viewer sees PII masked.

## P4: Sitecore integration
**Deliverables**
- `samples/head-integration`: a Next.js route handler that forwards Cloud SDK events server-side and renders recommendations.
- A Sitecore Personalize Connection plus a decision model with a programmable node, set up in a sandbox tenant.
- CDP Sync Worker: trait projection and data-extension upserts, with retry and backoff.
- IDENTITY handling and the guest merge.
- CDP batch export backfill job.
- Sitecore OrderCloud order webhook (JSON catalog stays in use).

**Exit criterion:** end-to-end demo in the sandbox. A shopper browses and chats on the site; facts appear; a Personalize experience shows the recommendations; a CDP segment built on `sm_*` traits picks up the guest.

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

## P6: Sitecore OrderCloud connector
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
| Sample product JSON (a few products, including Sitecore Content Hub fields) | P1 |
| OpenAI API key for dev (already available) | P1 |
| Consent source decision (CMP / where consent is stored) | P2 |
| Sitecore CDP & Personalize sandbox: client key, API credentials, point of sale | P4 |
| Sitecore OrderCloud sandbox marketplace and API client | P4 (webhooks), P6 |
| Target hosting for the first non-local environment (Azure, AWS or on-prem) | P5 |

## Approach
- Each phase ends with a demo and a short review against its exit criterion.
- ADRs are updated whenever a decision changes. New decisions get new ADRs.
- Implementation starts only after this plan and the [solution architecture](architecture/solution-architecture.md) are approved.
