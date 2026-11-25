# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

**Memorith for Sitecore** is a self-hosted, permissively licensed visitor-memory and recommendation service for SitecoreAI sites **of any business vertical**. It learns facts about visitors from their behaviour and conversations, and recommends items. It integrates with Sitecore CDP, Sitecore Personalize, Sitecore Experience Edge and Sitecore Content Hub, and optionally (retail) with Sitecore OrderCloud. The repository folder is still called `SitecoreMemory`; the product and code name is **Memorith**.

- **Vertical packs.** Everything that depends on the business lives in a vertical pack, selected per tenant ([ADR-0015](docs/adr/0015-vertical-packs.md)): the prompt fragment, predicates, item kinds, fact rules, event aliases, explanation texts and the CDP trait map. The built-in packs are `retail` and `travel`.
- **Code names stay retail.** In code, a catalog item is still `product` / `sku`, and prompt delimiters still say `<shopper_text>`; read them as "item" and "visitor".
- **The demo** is the SitecoreAI **Skywings** travel site, which lives in its own repository ([ADR-0016](docs/adr/0016-travel-demo-skywings.md), [docs/demo/travel-skywings.md](docs/demo/travel-skywings.md)).

**Status:** the architecture is approved as a draft and implementation is under way. Work follows [docs/implementation/agent-plan.md](docs/implementation/agent-plan.md), which lists tasks with dependencies and acceptance criteria. Pick up the next unblocked task there, and tick it off when it's done. For the demo, follow the critical path in [docs/project-plan.md](docs/project-plan.md#critical-path-to-the-demo).

## Source of truth

| Need | Read |
|---|---|
| Architecture, data model, API, message contracts | [docs/architecture/solution-architecture.md](docs/architecture/solution-architecture.md) |
| Why a decision was made | [docs/adr/](docs/adr/) (0009 is superseded by 0011; 0015 vertical packs; 0016 travel demo) |
| The demo: scenario, Skywings install runbook, site changes | [docs/demo/travel-skywings.md](docs/demo/travel-skywings.md) (origin notes, in Russian: [docs/ai-memory-demo-context.md](docs/ai-memory-demo-context.md)) |
| Phases and exit criteria | [docs/project-plan.md](docs/project-plan.md) |
| LLM cost model and constraints | [docs/llm-cost-analysis.md](docs/llm-cost-analysis.md) |
| Diagrams | `docs/diagrams/*.html` (rendered); edit the JSON in `docs/diagrams/src/` |

If the code has to diverge from these documents, update the document in the same change. If it changes a decision, add a new ADR; don't edit an accepted one.

## Commands

Build and test work now; the others apply once the task that adds them is done. Keep this section in step with reality.

```bash
dotnet build Memorith.slnx                                  # build everything (.slnx is the .NET 10 default solution format)
dotnet test Memorith.slnx                                   # all tests (integration tests need Docker)
dotnet test --project tests/Memorith.Core.Tests --filter-class "*WriteCycle*"     # a single class (or --filter-method "*Name*")
MEMORITH_SAMPLE_CATALOG="$PWD/data/examples/OrderCloud_products.json" dotnet test --project tests/Memorith.Connectors.Catalog.Json.Tests --filter-class "*LocalClientFeed*"  # local-only: map the real (git-ignored) client feed; skipped when unset
pwsh scripts/license-check.ps1                              # NuGet license scan, same as CI (policy: build/license-allowlist.json); exit 1 = violation
pwsh scripts/license-check.ps1 -Path build/license-fixture/LicenseFixture.csproj  # must fail: proves the scan catches FluentAssertions 8
dotnet publish src/Memorith.Api -c Release --os linux --arch x64 -t:PublishContainer  # container image to local Docker (also Workers, Admin)
dotnet run --project src/Memorith.AppHost                   # whole stack locally (Aspire + Docker Desktop), dashboard URL printed
dotnet run --project src/Memorith.Admin -- seed-admin --user <name> [--role Viewer|Editor|PrivacyOfficer|Admin]...  # staff account (default role Admin; needs ConnectionStrings__memorith); prompts for the password, or reads it from $MEMORITH_ADMIN_PASSWORD or the first stdin line with --password-stdin (never an argument); applies the admin identity migrations first; an existing user is left unchanged (exit 0)
dotnet run --project src/Memorith.Admin -- migrate         # apply the admin identity migrations (schema admin_identity) and exit; the AppHost runs it as `admin-migrator` after `migrator`
dotnet ef migrations add <Name> --project src/Memorith.Admin --context AdminIdentityDbContext --output-dir Identity/Migrations   # admin identity migration (its own design-time factory)
dotnet run --project src/Memorith.Workers -- create-api-key --tenant dev --name head  # API key for POST /v1/events (creates the tenant if new; prints the key once; needs ConnectionStrings__memorith; optional --scope events:write)
dotnet run --project tests/Memorith.Evaluation -- ping --role Extraction          # one real call through the role resolver: model, tokens, estimated $
dotnet run --project tests/Memorith.Evaluation -- extraction --model gpt-5-nano [--prompt extraction.v1] [--cases "frag-*"] --verbose   # golden-set evaluation (real calls, cents); format in tests/Memorith.Evaluation/golden/extraction/README.md
dotnet run -c Release --project tests/Memorith.Recommendations.Benchmarks -- --filter "*"   # engine benchmarks (manual, never in CI)
dotnet ef migrations add <Name> --project src/Memorith.Infrastructure   # design-time factory; no startup project needed
dotnet run --project src/Memorith.Workers -- migrate        # apply EF migrations and exit (needs ConnectionStrings__memorith); Wolverine creates its own `wolverine` schema at startup
dotnet run --project src/Memorith.Workers -- compute-reco-data --tenant <name>    # recompute co_purchase + popular_items once (omit --tenant for all tenants); scheduled by Recommendation:Jobs:Enabled
dotnet run --project src/Memorith.Workers -- create-api-key --tenant <name> --name <client> [--scope events:write|memory:read|memory:write]...  # dev API key, printed once (default: all scopes)
dotnet run --project src/Memorith.Workers -- sync-catalog --tenant <name>   # one catalog sync now (Catalog section; default feed ../../samples/catalog, relative to src/Memorith.Workers), print counts, exit
```

The scheduled catalog sync is the CatalogSync worker role: `Catalog__Sync__Enabled=true` and `Catalog__Sync__Tenant=<name>` on the Workers (interval `Catalog:Sync:Interval`, default 1 h). Without an OpenAI key the sync still stores products and leaves them un-embedded for the next run.

Secrets for local runs (for example the OpenAI key) go in user-secrets on the AppHost (`dotnet user-secrets set "Ai:Providers:openai:ApiKey" <key> --project src/Memorith.AppHost`), never in `appsettings*.json`. The AppHost passes the key to Api, Workers and Admin as a secret parameter (`Ai__Providers__openai__ApiKey`). For a first Admin account on a local run, set `dotnet user-secrets set "Parameters:admin-password" <password> --project src/Memorith.AppHost` (user name `Parameters:admin-user`, default `admin`): `admin-migrator` creates it once if missing, then sign in at the `admin` resource's URL. `Memorith.Evaluation` has its own user-secrets store: `dotnet user-secrets set "Ai:Providers:openai:ApiKey" <key> --project tests/Memorith.Evaluation` (or the environment variable `Ai__Providers__openai__ApiKey`).

## Architecture in one screen

- **One Postgres + pgvector** is the system of record. It is also the default message transport (Wolverine) and the default L2 cache (an UNLOGGED `cache_entry` table). Valkey and RabbitMQ / Azure Service Bus / Kafka are optional, switched on by configuration.
- **Processes:**
  - `Memorith.Api`: public HTTP API, stateless.
  - `Memorith.Workers`: one executable; each role is enabled by configuration (Ingestion, Extraction, Recommendation, RecommendationJobs, CdpSync, CatalogSync).
  - `Memorith.Admin`: Blazor staff panel.
  - `Memorith.AppHost`: Aspire orchestration.
- **Three paths, plus conversation:**
  1. **Memory (asynchronous, LLM):** signals → per-guest batch → extraction → write cycle (ADD / UPDATE / DELETE / no change) → `MemoryChanged` → `guest_profile` update.
  2. **Warm-up (asynchronous, no LLM by default):** `SessionStarted` → recommendation engine → session cache with a sliding TTL.
  3. **Read (synchronous):** `GET /v1/recommendations/{guestRef}` → L1 / L2 → compute inline on a miss → live filters (stock/price where the pack maps them).
  4. **Conversation (synchronous, LLM; planned, T4d.5):** `POST /v1/assistant/{guestRef}/turns` → the visitor's text stored as a CHAT signal (which then follows path 1) → reply from the `Assistant` role. It never touches the recommendation caches.
- **The recommendation logic** lives only in `Memorith.Core.Recommendations`. The API (inline compute), the workers (warm-up) and the Admin playground all call this one library. Don't copy it elsewhere.
- **LLM access** goes only through `Microsoft.Extensions.AI` (`IChatClient`, `IEmbeddingGenerator`), resolved by **role** (`Extraction`, `Consolidation`, `Rerank`, `Embedding`, `Playground`, and `Assistant` once T4d.5 is done) from `Ai:Roles` configuration. Never reference a provider SDK or hard-code a model name in domain code.

## Rules that must hold

- **No LLM call and no per-request rebuild on the read path.** Recommendations are never precomputed for all guests, and `CatalogChanged` never fans out to rebuild them (ADR-0011). The assistant endpoint is a separate conversation path; it must not share code paths or caches with `RecommendationReader`.
- **No vertical-specific logic in code.** Subjects, predicates, item kinds, fact-to-attribute rules, event names, explanation texts and CDP trait keys belong in a vertical pack, or in config (ADR-0015). Code may only know predicate *semantics* (`positive`, `negative`, `state`, `experienced`). The `retail` pack must keep today's behaviour, so existing tests stay green.
- **Messages about a guest are partitioned by `guestId`.** The write cycle must never run concurrently for the same guest.
- **`tenant_id` on every table and every query.**
- **The write cycle is one transaction:** fact change, `fact_audit` row and outbox message.
- **Facts come only from text, through the LLM.** Behaviour signals produce aggregates in code and never reach an LLM.
- **Privacy:**
  - Check consent at intake.
  - Filter out sensitive categories before storing anything.
  - Store emails only as SHA-256 hashes.
  - Every admin access to a real guest writes `admin_access_log`.
- **Admin playground runs are dry runs.** They write nothing except `admin_access_log`: no facts, no profile, no cache, no messages, no CDP sync. Tests enforce this.
- **gpt-5-family models run with minimal reasoning effort and a `MaxOutputTokens` cap.** Reasoning tokens are billed as output.
- **Licenses: permissive only** (ADR-0008). Do **not** add MassTransit v9+, MediatR v13+, AutoMapper v15+, FluentAssertions v8+, Redis 7.4+, or any SSPL / BSL / AGPL / commercial package. Use built-in DI and handlers, hand-written mapping or Mapster, and xUnit + Shouldly. CI fails on a disallowed license (`scripts/license-check.ps1`). A package without SPDX license metadata needs a reviewed entry in `packageOverrides` in `build/license-allowlist.json`, with a reason.
- **Admin identity** lives in the `admin_identity` schema of the same Postgres, with its own `DbContext` and DB role. API and worker code must not reference it (it sits in `src/Memorith.Admin/Identity`; an architecture test checks Api, Workers, Infrastructure and Core). Every Admin page requires a signed-in staff role (fallback policy); gate actions with `AdminPolicies` (`CanView`, `CanEdit`, `CanErase`, `CanAdminister`), and mark only login-type pages `[AllowAnonymous]`. A migration that adds a table Admin must write to also grants it to `memorith_admin` (default grant is `SELECT` only).

## Conventions

- .NET 10, nullable enabled, warnings as errors, central package management (`Directory.Packages.props`).
- Minimal APIs with OpenAPI. Routes are versioned with the `/v1` prefix.
- Message contracts are immutable `record`s in `Memorith.Core/Messages`.
- Messages about a guest implement `IGuestMessage` (partitioned by guest id; other ordered messages implement `IPartitionedMessage`). Outside handlers, publish with `IMessagePublisher` and commit with `IUnitOfWork` (Wolverine EF Core outbox on `MemorithDbContext`); inside a Wolverine handler, return the outgoing messages instead. Only `Memorith.Workers` handles messages (`MessagingRole.Processor`); the API is `PublishOnly`.
- Workers register persistence with `AddMemorithPersistence(retryOnFailure: false)`: Wolverine won't start a transactional EF Core handler under Aspire's retrying strategy, so transient DB errors are retried by Wolverine's error policy instead. Handler classes in `Memorith.Infrastructure` must not end in `Handler`/`Consumer` (Wolverine scans that assembly, so the API would load them); include them explicitly with `services.ConfigureWolverine(o => o.Discovery.IncludeType(...))`, as `AddMemorithIngestion` does.
- Cache through `HybridCache` only (`builder.AddMemorithCaching()`; `Cache:L2` = `postgres` | `valkey` | `none`). The cache is shared by all tenants and has no tenant filter, so every tenant-scoped key starts with the tenant: build keys with `CacheKeys.ForTenant(tenantId, "area", ...)` → `t:{tenantId}:area:...` (`CacheKeys.Global(...)` → `g:...` for tenant-independent data). HybridCache has no sliding expiry: the recommendation session cache (`RecommendationSessionCache`, key `t:{tenantId}:reco:{guestId:N}:{slot}:{profileHash}`) slides by rewriting an entry on a hit after `Recommendation:Session:RefreshAfter`.
- Recommendation serving (engine + DB candidate providers, session cache, read path) is registered once by `AddMemorithRecommendations` for both API and Workers. The read path passes `Rerank = false`; only the warm-up may rerank. The admin playground calls `IRecommendationEngine` directly, never the session cache or `RecommendationReader` (they write the cache).
- Regexes over shopper or model text use `[GeneratedRegex(..., RegexOptions.NonBacktracking)]` (linear time, so no ReDoS) and **no `matchTimeoutMilliseconds`**: a wall-clock timeout also fires when the thread is merely paused (GC, CPU load), which made guards throw under load. Patterns from configuration or vertical packs (pre-filter phrases, guard phrases) are **plain phrases**, matched case-insensitively at word boundaries with `PhraseMatcher` (Core), never regexes.
- Prompts are versioned files in `src/Memorith.Infrastructure/Ai/Prompts/` (e.g. `extraction.v1.md`), embedded and loaded with `PromptLibrary.Get("extraction.v1")`. The prompt version is recorded in `fact_audit.actor`. A changed prompt is a new file (`.v2`), never an edit of a released one. Shopper text goes into prompts only inside the `<shopper_text>` delimiters (`FactExtractor.Defuse`), never into the system message.
- New facts (extracted, explicit, and later merged ones) go through `FactWriteCycle` (guest lock, `FactDecisionRules`, one `fact_audit` row per change); don't insert into `memory_fact` directly.
- Tests use xUnit v3 on Microsoft.Testing.Platform (set in `global.json`), not VSTest: filter with `--filter-class` / `--filter-method` / `--filter-query`, not `--filter "FullyQualifiedName~..."`. Don't add `Microsoft.NET.Test.Sdk` or `xunit.runner.visualstudio`.
- Unit tests sit next to each domain project. Integration tests use Testcontainers (`pgvector/pgvector:pg17`). Tests never call a real LLM; use the fake `IChatClient` / `IEmbeddingGenerator` from `tests/Memorith.TestKit`. Only `Memorith.Evaluation` calls real models, and only when run manually.
- `data/` holds real client exports and is git-ignored. Never copy it, or any record from it, into the repository; tests use synthetic fixtures such as `samples/catalog/`.
- Catalog: `ICatalogSource` streams raw JSON records; `CatalogFieldMapper` (Core) maps them to `ProductData` with the `Catalog` config section (ADR-0014). Don't add product fields to code for one client's feed: map them in config or leave them in `attributes`. Different item types in one catalog (destinations and hotels) are **item kinds** with per-kind maps (`Catalog:Kinds`, T3c.4), not new tables.
- Vertical packs (T3c.1): built-in packs are `src/Memorith.Infrastructure/Verticals/{name}/pack.json` (embedded); custom ones load from `Vertical:PacksPath`. Read a tenant's pack with `IVerticalPackProvider.Get(tenantId)` (registered by `AddMemorithVerticals`, validated on start); pure Core code takes the pack's parts as parameters (`PredicateVocabulary`, phrases, `ProfileCompositionSettings.WithPack`). Core tests get the real packs from `TestVerticals.Retail` / `.Travel` (TestKit); `FixedVerticalPackProvider` gives every tenant one pack. Selection and overrides: `Vertical:Pack`, `Vertical:Tenants:{tenantId}:Pack`, `Vertical:Packs:{pack}:...`, `Vertical:Tenants:{tenantId}:Overrides:...`.
- Prompts per vertical (from T3c.2): `extraction.v3.md` is a generic template, and the pack's fragment lives in `Ai/Prompts/verticals/{pack}.v{n}.md`. A changed fragment is a new file, like any prompt. The audit actor records both versions (`{model}/extraction.v3+travel.v1`).
- Skywings code (chat widget, ranked listings, the "Why we suggest this" block, demo login) lives in the separate Skywings repository. This repository holds only the reusable head kit (`samples/head-integration`), the travel config (`samples/verticals/travel/`) and the demo scripts.
- Sitecore API details (CDP REST, Personalize Connections, Experience Edge GraphQL, Content SDK, Marketer MCP, Marketplace SDK) and OrderCloud SDK usage: check the current Sitecore and OrderCloud documentation before implementing, and record any limits you find in the architecture document's risks table.

## Environment notes

- The development machine runs Windows. The Bash tool is Git Bash, and inline heredocs that contain apostrophes can fail to parse. Write longer scripts to a file in the scratchpad, then run the file.
- Diagrams are built with the `archify` skill: edit `docs/diagrams/src/<name>.json`, then run `node <archify>/bin/archify.mjs finalize <type> docs/diagrams/src/<name>.json docs/diagrams/<name>.html --quality showcase --json` from the repository root.
