# Memorith: Implementation Plan for Agents

This plan breaks the [project plan](../project-plan.md) into tasks, each sized for one Claude Code agent session. Every task states what it depends on, what to read first, what to build and how to check it's done. Agents work through it in order; tasks in the same **parallel group** can run at the same time, on separate branches or worktrees.

## How to work a task

1. **Pick** the lowest-numbered task whose dependencies are all ✅ and that isn't 🚫 blocked. Mark it 🔄 in the status column.
2. **Read** the documents listed under *Read*, plus [CLAUDE.md](../../CLAUDE.md) and its *Rules that must hold*.
3. **Build** exactly the scope listed. If a task turns out to need something outside its scope, add a new task to this plan rather than widening the current one.
4. **Check:**
   - `dotnet build Memorith.slnx` passes with zero warnings.
   - `dotnet test Memorith.slnx` passes.
   - The task's acceptance checks pass.
5. **Keep the docs in step:**
   - If the commands changed, update CLAUDE.md.
   - If the design turned out different, update the architecture document. If a decision changed, add a new ADR.
6. **Finish:** mark the task ✅, add a one-line note about anything surprising, and commit with a message prefixed by the task ID (for example `T2.4: extraction write cycle`).

**Definition of done for every task:**
- Tests cover the new behaviour.
- No new package with a disallowed license (ADR-0008).
- No real LLM calls in tests.
- `tenant_id` is respected throughout.
- OpenTelemetry spans and metrics exist for every new handler or endpoint.

**Legend:** ⬜ todo · 🔄 in progress · ✅ done · 🚫 blocked (reason in the Blockers table)

---

## Blockers and inputs needed

| ID | Needed | Blocks | Owner |
|---|---|---|---|
| B1 | ~~Sample product JSON~~ **Resolved:** `data/examples/OrderCloud_products.json` (220 products, flat array, Content Hub fields pre-merged). `data/` is git-ignored client data; tests use synthetic fixtures | — | Client |
| B2 | ~~OpenAI API key for development~~ **Resolved:** in AppHost user-secrets (forwarded to every service). `ping` verified on 2026-11-05: gpt-5-nano with 0 reasoning tokens, and `text-embedding-3-small` at 512 dims. Evaluation runs need the key in its own user-secrets or as `Ai__Providers__openai__ApiKey` | — | Client |
| B3 | Consent source (which CMP; where consent is recorded) | Taking T2.1 to production (development can use a stub) | Client |
| B4 | Sitecore CDP & Personalize sandbox: client key, API credentials, point of sale | T4.1–T4.6 | Client |
| B5 | Sitecore OrderCloud sandbox marketplace and API client | T4.7, T6.1–T6.2 | Client |
| B6 | ~~CI platform (Azure DevOps or GitHub) and container registry~~ **Resolved: GitHub Actions + ghcr.io** (the repository is on GitHub) | — | Team |
| B7 | ~~License for Memorith itself~~ **Resolved: MIT** (`LICENSE` added) | — | Client |
| B8 | Sitecore Marketplace developer access | T7.1–T7.2 | Client |

---

## P0: Foundations

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T0.1 | Repository bootstrap | — | — | ✅ |
| T0.2 | Solution and project skeletons | T0.1 | — | ✅ |
| T0.3 | Aspire AppHost and ServiceDefaults | T0.2 | A | ✅ |
| T0.4 | Persistence base and migrations | T0.2 | A | ✅ |
| T0.5 | Messaging (Wolverine) | T0.4 | B | ✅ |
| T0.6 | HybridCache with Postgres L2 and optional Valkey | T0.4 | B | ✅ |
| T0.7 | AI abstraction by role | T0.2 | A | ✅ |
| T0.8 | CI pipeline and license scan | T0.2 | A | ✅ |

### T0.1: Repository bootstrap
- **Read:** CLAUDE.md, ADR-0001, ADR-0008.
- **Do:**
  - `git init`; add `.gitignore` (dotnet + node), `.editorconfig`, `global.json` (.NET 10 SDK).
  - `Directory.Build.props`: `net10.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`, analyzers on.
  - `Directory.Packages.props` (central package management).
  - Developer `README.md` at the root (`LICENSE` already exists: MIT).
- **Accept:** `dotnet --version` matches `global.json`; the repository has its first commit.
- **Note:** also added `.gitattributes` (LF by default) to stop CRLF warnings. IDE0005 (unused usings) only runs at build time with `GenerateDocumentationFile=true`, so that is on and CS1591 (missing XML docs) is suppressed.

### T0.2: Solution and project skeletons
- **Read:** architecture document §15.
- **Do:**
  - Create `Memorith.slnx` with every project from §15:
    - `src/`: AppHost, ServiceDefaults, Api, Workers, Admin, Core, Core.Recommendations, Infrastructure, Connectors.Sitecore, Connectors.OrderCloud, Connectors.Catalog.Json.
    - `tests/`: Core.Tests, IntegrationTests, Admin.Tests, Evaluation, and **TestKit** (fakes for `IChatClient`, `IEmbeddingGenerator` and the clock, and test data builders).
  - Project references only point inward: Core has no infrastructure dependencies, and connectors depend on Core.
  - Add one placeholder test per test project.
- **Accept:** `dotnet build` and `dotnet test` pass. An architecture test (e.g. NetArchTest, MIT) asserts that Core doesn't reference Infrastructure, EF Core or provider SDKs.
- **Note:** the .NET 10 SDK creates `Memorith.slnx` (XML solution), so docs now say `.slnx`. xUnit v3 4.x only runs on Microsoft.Testing.Platform, so `global.json` opts `dotnet test` into MTP (filter with `--filter-class`, not VSTest `--filter`). TestKit has only `FakeClock` for now; the `IChatClient` / `IEmbeddingGenerator` fakes come with T0.7, which owns the AI packages. The AppHost suppresses ASPIRE010 (no Aspire CLI bundle needed) and stays empty until T0.3.

### T0.3: Aspire AppHost and ServiceDefaults
- **Read:** ADR-0002, architecture document §11.
- **Do:**
  - ServiceDefaults: OpenTelemetry, health checks (`/health/live`, `/health/ready`), resilience, service discovery.
  - AppHost:
    - Postgres from the `pgvector/pgvector:pg17` image with a data volume, and a `memorith` database.
    - Api, Workers and Admin projects referencing the database.
    - A parameter `UseValkey` (default false) that adds a Valkey container and passes its connection only when true.
    - A parameter `Broker` (default `postgres`).
- **Accept:** `dotnet run --project src/Memorith.AppHost` starts everything and every resource shows healthy in the dashboard. A README section explains how to run locally on Windows.
- **Note:** on Windows the DCP proxy's `::1` listener hung, so with `Host=localhost` the migrator timed out; the Postgres and Valkey endpoints are bound to `127.0.0.1`. Health probes use the `http` endpoint (the dev certificate may be untrusted), and Admin skips the HTTPS redirect for `/health`. `UseValkey` / `UsePgAdmin` change the model's shape, so they are read from configuration (`Parameters:<Name>` or `--UseValkey true`), not as deferred parameters; `Broker` is a real parameter whose default lives in AppHost `appsettings.json` (a value passed to `AddParameter` in code can't be overridden).

### T0.4: Persistence base and migrations
- **Read:** architecture document §4.5.
- **Do:**
  - `MemorithDbContext` in Infrastructure, using EF Core + Npgsql + `Pgvector.EntityFrameworkCore`.
  - Entities for `tenant`, `guest`, `identity_link`, `consent` and `signal` (other tables come with their own tasks).
  - The `vector` extension; `signal` partitioned by month through raw SQL in the migration.
  - A unique key on `(tenant_id, event_id)`.
  - A global query filter, or a repository convention, that enforces `tenant_id`.
  - A migration runner: the AppHost runs `Memorith.Workers -- migrate` before the other services start.
- **Accept:** an integration test (Testcontainers) applies the migrations to an empty database, inserts a signal twice with the same `event_id` and gets exactly one row.
- **Note:** Postgres only allows unique indexes on a partitioned table that include the partition key, so `(tenant_id, event_id)` is the primary key of a separate non-partitioned `signal_dedupe` table that `ISignalWriter` claims with `INSERT ... ON CONFLICT DO NOTHING` in the signal's transaction; `signal`'s own key is `(id, occurred_at)`. Future partitions come from `SELECT memorith_ensure_signal_partitions(n)` (for T5.2). The tenant filter is an EF 10 named query filter (`MemorithDbContext.TenantFilter`); with no tenant set, filtered queries return nothing. `dotnet ef` uses Infrastructure as its own startup project (design-time factory).

### T0.5: Messaging (Wolverine)
- **Read:** ADR-0007, architecture document §3 (messages).
- **Do:**
  - Message records in `Core/Messages`: `SignalReceived`, `SessionStarted`, `ExtractionBatchReady`, `IdentityLinked`, `MemoryChanged`, `CatalogChanged`, `GuestErased`.
  - Wolverine with the Postgres transport and a durable outbox on `MemorithDbContext`.
  - Ordered handling per `guestId`, using Wolverine's partitioned or grouped sequential messaging (check the current Wolverine docs for the exact API).
  - Transport chosen by configuration (`Messaging:Transport = postgres | rabbitmq | azureservicebus | kafka`); only postgres is implemented now, and the others throw `NotSupportedException` until T5.4.
- **Accept:**
  - Messages published inside a DB transaction that rolls back are never delivered.
  - Two messages for the same guest are handled in order, while messages for different guests are handled in parallel.
- **Note:** Wolverine 6.61 needs `WolverineFx.RuntimeCompilation` for runtime codegen. Exclusive partition listeners are spread over every registered node regardless of handlers, so the API runs `ServerlessWithOutbox` (not a cluster member) and routes `IPartitionedMessage` to the `memorith_partition{n}` queues with a custom route source using Wolverine's hash; workers use `GlobalPartitioned` + `UseShardedPostgresqlQueues`. Wolverine provisions its `wolverine` schema at startup (no EF migration). Also added a hard timeout to the AppHost startup test.

### T0.6: HybridCache with Postgres L2 and optional Valkey
- **Read:** ADR-0006.
- **Do:**
  - Register `HybridCache`.
  - Write `PostgresDistributedCache : IDistributedCache` backed by the UNLOGGED `cache_entry` table (absolute and sliding expiry), plus a cleanup background service.
  - `Cache:L2 = postgres | valkey | none`; valkey uses `Microsoft.Extensions.Caching.StackExchangeRedis`.
- **Accept:** the same integration test suite passes against the Postgres L2 and against Valkey (Testcontainers `valkey/valkey`). Sliding expiry is verified with a fake clock.
- **Note:** Npgsql EF supports `IsUnlogged()`, so the `AddCacheEntry` migration needs no raw SQL; the table gained `absolute_expires_at` (cap for sliding renewals). HybridCache returns before its L2 write finishes, and RedisCache truncates absolute dates to whole seconds, so tests wait for the L2 write and keep Valkey timelines in whole seconds. ServiceDefaults must add the `Memorith.Cache` meter and activity source to OpenTelemetry (T0.3).

### T0.7: AI abstraction by role
- **Read:** ADR-0003, ADR-0004, architecture document §8, llm-cost-analysis §7.
- **Do:**
  - `IAiRoleResolver`, which returns an `IChatClient` or `IEmbeddingGenerator` for a role, built from `Ai:Providers` and `Ai:Roles`.
  - Providers: OpenAI (`Microsoft.Extensions.AI.OpenAI`) and Ollama, or any OpenAI-compatible endpoint.
  - Middleware: OpenTelemetry (tokens and estimated $ by role, model and tenant, using a configurable price table), retry and timeout, and a **budget guard** (daily tokens per tenant; throws `BudgetExceededException`).
  - Defaults enforced for each role: `ReasoningEffort` and `MaxOutputTokens`.
  - Fakes in TestKit.
- **Accept:**
  - Unit tests: role resolution, budget guard, and cost metric calculation.
  - A manual smoke test (`dotnet run --project tests/Memorith.Evaluation -- ping --role Extraction`) works with the key from B2.
- **Note:** MEAI 10.11 `ReasoningEffort` has no `minimal` and its `None` is sent as `"none"`, which gpt-5/nano/mini reject, so `minimal` goes through the OpenAI raw `ChatCompletionOptions.ReasoningEffortLevel` (OPENAI001-suppressed, in `AiReasoningEffort.cs` only); the ping was verified on the wire against a local stub, not yet with the real key (B2). Tests are in the new `tests/Memorith.Infrastructure.Tests`; ServiceDefaults must add the `Memorith.Ai` meter and activity source to OpenTelemetry for export (T0.3).

### T0.8: CI pipeline and license scan
- **Read:** ADR-0008.
- **Do:**
  - A pipeline that restores, builds, tests (with Docker for Testcontainers), runs a NuGet license scan (e.g. the `nuget-license` tool) against an allow-list, and builds container images with `dotnet publish /t:PublishContainer`.
  - Add a fixture project that references a disallowed package, to prove the scan fails.
- **Accept:** the pipeline is green on main; the fixture branch fails at the license step.
- **Note:** instead of a fixture branch, `build/license-fixture/` (not in the solution, references FluentAssertions 8) is scanned on every run and the step requires exit code 1. nuget-license 4.0.18 can't express version-ranged bans, so `scripts/license-check.ps1` adds a version blocklist; NetArchTest.Rules and Mono.Cecil have no SPDX metadata and are overridden to MIT per exact version.

---

## P1: Catalog

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T1.1 | Canonical Product + JSON catalog source | T0.4 | C | ✅ |
| T1.2 | Sitecore Content Hub content source | T1.1 | — | ⬜ |
| T1.3 | Catalog Sync Worker + product embeddings | T1.1, T0.5, T0.7 | — | ✅ |
| T1.4 | Internal product search + relevance check | T1.3 | — | ⬜ |

### T1.1: Canonical Product + JSON catalog source
- **Read:** architecture document §4.5 and §7, ADR-0014. Look at the shape of `data/examples/OrderCloud_products.json` (real client data, git-ignored: **never copy it into the repository**).
- **Do:**
  - The `Product` entity with the flexible schema from ADR-0014:
    - The required `sku`.
    - Nullable promoted fields.
    - `attributes jsonb` with a GIN index.
    - `content_hash`.
    - Unique `(tenant_id, sku)`.
    - A migration.
  - `ICatalogSource` (an async stream of raw records plus per-record errors).
  - A `CatalogFieldMapper` in Core: a declarative map from config (`Catalog:FieldMap`, `Split`, `Ignore`) that turns any JSON object into a `Product`.
    - Only the id is required.
    - Type coercion: numbers from strings, booleans from strings.
    - Empty strings and nulls are dropped; split fields become string arrays.
    - A stable `content_hash`: canonical JSON with sorted keys.
  - `JsonFileCatalogSource` in `Memorith.Connectors.Catalog.Json`. It reads a folder (path and pattern from config) of files holding either one JSON array or JSON Lines, and streams large files without loading them whole.
  - `samples/catalog/`: a small **synthetic** fixture (about 10 invented products) with the same shape as the client feed. Include one record without `sku`, one with a wrong-typed price and one with an extra unknown field.
- **Accept:**
  - Unit tests map the fixture: promoted fields are typed, unknown fields land in `attributes`, and split fields are arrays.
  - Malformed records are reported and skipped without failing the batch.
  - A second field map (for example `"Id": "productId"`) works with no code change.
  - A local-only check (skipped when the file is absent) maps all 220 products in `data/examples/OrderCloud_products.json` with zero errors.
- **Note:** the mapper produces a tenant-free `ProductData`; `new Product(...)` / `Product.Apply(...)` (returns false when the hash is unchanged) tie it to a tenant, ready for T1.3's upsert. The field map is app configuration for now, not per tenant. `JsonSerializer.DeserializeAsyncEnumerable` buffers, so a syntax error late in a small file swallowed earlier good records; the array reader is an incremental `Utf8JsonReader` parser instead. Connector tests live in the new `tests/Memorith.Connectors.Catalog.Json.Tests`; the local check runs with `MEMORITH_SAMPLE_CATALOG` set (220/220 mapped, 0 errors).

### T1.2: Sitecore Content Hub content source
- **Do:**
  - `IProductContentSource`.
  - If the JSON already contains Content Hub fields, implement `MergedJsonContentSource`. The first client feed does: `description` and `image` (Content Hub public links) are pre-merged.
  - Otherwise stub `ContentHubContentSource`, check the Content Hub API in its documentation, and record what's needed in the architecture document's risks table.
- **Accept:** a product's description and attributes are enriched from the content source in tests.

### T1.3: Catalog Sync Worker + product embeddings
- **Do:**
  - A CatalogSync worker role: scheduled plus on-demand sync, upsert by SKU, `content_hash`.
  - An embedding text builder driven by `Catalog:Embedding:Fields` (ADR-0014; default: name, brand, categories, description).
  - Embed only new or changed products, through the `Embedding` role at 512 dimensions.
  - `product_embedding` with an HNSW index.
  - Publish `CatalogChanged`.
- **Accept:**
  - A second sync with no changes makes **zero** embedding calls (asserted with the fake generator).
  - Changing one product re-embeds only that product.
- **Note:** `CatalogSync` (Infrastructure) does upsert → missing-product policy (`Catalog:Sync:MissingProducts`, default `Keep`; `Deactivate` sets `removed_at`) → embed, one tenant at a time behind a Postgres advisory lock; on demand it's `Memorith.Workers sync-catalog --tenant <name>`. Surprises: Wolverine's application assembly was Memorith.Infrastructure (where `AddWolverine` runs), so no Workers handler was ever discovered; `Program.cs` now includes the Workers assembly explicitly. Aspire's retrying execution strategy holds the `DbContext` that created it, so that context must stay alive until `ExecuteAsync` returns (EventIntake's request-scoped context does); tests that register persistence with a plain connection string get a non-retrying strategy and never see this, so the sync tests use the host-builder `AddMemorithPersistence()`.

### T1.4: Internal product search + relevance check
- **Do:**
  - An internal endpoint `GET /internal/v1/products/search?q=` (Admin-only API key), backed by vector search.
  - 20 hand-written queries with expected products in `tests/Memorith.Evaluation/catalog-queries.json`, plus an `evaluation catalog` command.
- **Accept:** at least 16 of 20 queries have an expected product in the top 10 when run with the real key.

---

## P2: Memory core

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T2.1 | Events API, API keys, consent gate | T0.5 | D | ✅ |
| T2.2 | Ingestion Worker: aggregates, sessions, batching | T2.1 | — | ✅ |
| T2.3 | Fact model, audit, lifecycle | T0.4 | D | ✅ |
| T2.4 | Extraction pipeline and write cycle | T2.2, T2.3, T0.7 | — | ✅ |
| T2.5 | Memory API endpoints | T2.3 | — | ✅ |
| T2.6 | Extraction evaluation harness | T2.4 | — | ✅ |
| T2.7 | Admin guest explorer v0 (read-only, development only) | T2.3 | — | ⬜ |
| T2.8 | `extraction.v3`: who a fact is about (gift recipients) | T2.6 | — | ⬜ |
| T2.9 | Hold-out golden set (30–50 untouched cases) | T2.6 | — | ⬜ |

### T2.1: Events API, API keys, consent gate
- **Read:** architecture document §6.3, §9, §13.
- **Do:**
  - `POST /v1/events`, single or batch, with an OpenAPI schema and `kind` values VIEW, ADD, CHECKOUT, SEARCH, IDENTITY, ORDER, CHAT and REVIEW.
  - API keys: an `api_client` table with hashed keys, a tenant and scopes, and an authentication handler.
  - Tenant resolution from the key.
  - Consent gate behind `IConsentProvider`, with a stub implementation until B3 is resolved.
  - Persist signals idempotently and publish `SignalReceived` through the outbox.
  - Per-pod rate limiting.
- **Accept:**
  - Integration tests: a duplicate `eventId` returns 202 but creates no new row.
  - An event without consent is dropped and counted in a metric.
  - A wrong key returns 401; a key from another tenant can't write.
- **Note:** the API resolves or creates the guest at intake (after the consent gate), since `signal.guest_id` is a foreign key. Aspire's retrying execution strategy forbids a plain user transaction around `IMessagePublisher` + `ISignalWriter`, so intake runs each attempt in its own DI scope inside `CreateExecutionStrategy().ExecuteAsync` (architecture §6.3); later code that publishes outside handlers must do the same. Dev keys: `Memorith.Workers create-api-key`.

### T2.2: Ingestion Worker: aggregates, sessions, batching
- **Read:** architecture document §3, §4.2, §4.4.
- **Do:**
  - Resolve or create the guest and its `identity_link`. (The event's primary reference is already resolved at intake by `IGuestResolver`, because `signal.guest_id` is a foreign key; this task adds the further identities, such as `emailSha256` on IDENTITY, and merges.)
  - Behaviour aggregates with exponential decay (configurable half-life per dimension).
  - Session detection (inactivity gap, configurable): publish `SessionStarted` on the first signal of a session.
  - Text signals go into a per-guest batch window, closed at session end, after *N* signals or after *T* minutes, which publishes `ExtractionBatchReady`.
  - `Extraction:Mode = OnReturn`: anonymous, non-purchasing guests' batches are parked (`extraction_state = pending`) until a return, IDENTITY or ORDER event releases them.
  - When aggregates cross a threshold, publish `MemoryChanged`.
- **Accept:** unit tests cover decay maths and session boundaries. Integration tests check that the batch closes on each of the three triggers, and that `OnReturn` holds and then releases a batch.
- **Note:** time-based closing uses a timer table (`extraction_batch.due_at` + `ExtractionBatchTimer` → `ExtractionBatchDue`, handled in the guest's partition), not Wolverine scheduled messages (architecture §4.4). Parked signals use `extraction_state = deferred` (the existing enum value for `OnReturn`), not `pending`. Surprise: Wolverine refuses to start a transactional EF Core handler when Aspire's retrying execution strategy is on, so Workers now register persistence with `retryOnFailure: false` and retry transient Npgsql errors through a Wolverine error policy; and because `AddWolverine` runs in Infrastructure, Wolverine conventionally scans that assembly, so Infrastructure handler classes must not be named `*Handler` (the API would load them). The basic merge leaves `memory_fact` and `consent` rows on the source guest: fact consolidation is T4.5.

### T2.3: Fact model, audit, lifecycle
- **Read:** architecture document §4.1, ADR-0010, diagram 16.
- **Do:**
  - `memory_fact` (with an HNSW index on `embedding` and the `(tenant_id, guest_id, status)` index) and `fact_audit`.
  - A domain state machine for Candidate → Validated → Active → Superseded / Expired / Erased, plus Rejected, with transitions only through domain methods.
  - An expiry job for `expires_at`.
- **Accept:** state-machine unit tests cover every allowed and forbidden transition. The expiry job moves due intents to Expired and writes an audit row for each.
- **Note:** Core keeps the embedding as `ReadOnlyMemory<float>?` (no Pgvector in Core), converted to `vector(512)` in Infrastructure, so LINQ `CosineDistance` doesn't apply: similar-fact search is raw SQL `ORDER BY embedding <=> @q` (see the integration test). Beyond §4.5, `memory_fact` has `source` (extraction / behaviour / explicit), `created_at`, `updated_at` and a partial index for the expiry scan; `fact_audit` has `guest_id` and cascades with its fact. Rejected is reachable from Candidate and Validated; Erase works from Active, Superseded and Expired and clears text, value and embedding. EF materializes the `uuid[]` primitive collection as `List<Guid>`, so `FactAudit`'s backing field is a list. The expiry job (`Memory:Expiry`, `FactExpiryService`) does **not** publish `MemoryChanged` yet: follow-up in T2.4.

### T2.4: Extraction pipeline and write cycle
- **Read:** architecture document §4.3, diagram 11, llm-cost-analysis §3 and §7.
- **Do:**
  - Pre-filter (heuristics plus an optional cheap classifier).
  - Prompt `extraction.v1.md` with a JSON schema for structured output, putting the stable prefix first so it can be cached.
  - Sensitive-category filter and confidence threshold.
  - Embed the candidates, search similar active facts, decide by rules first, and use the `Consolidation` role only for ambiguous cases.
  - **One transaction** for the fact changes, `fact_audit` (actor = model + prompt version) and the `MemoryChanged` outbox message.
  - Handle `BudgetExceededException` by retrying later, without dropping the batch.
  - Follow-up from T2.5: reuse or extend `IFactWriter` (Core) / `FactWriter` (Infrastructure) for the write cycle. It already takes the per-guest row lock (`SELECT id FROM guest ... FOR UPDATE`) that the write cycle should also take, because explicit API writes run outside the guest-partitioned queue. Run explicit facts through the same ADD / UPDATE / no-change rules (today an explicit add only skips an exact duplicate and never supersedes). Reuse `SensitiveCategories` next to the model's category labels.
  - Follow-up from T2.3: the fact expiry job (`FactExpiryService`) should publish `MemoryChanged` per guest through the outbox in its batch transaction (add a `MemoryChangeSource.Expiry` member at the end), so T3.1's profile drops expired intents promptly.
- **Accept:**
  - Tests with a scripted fake `IChatClient` cover ADD, UPDATE (old fact superseded, `valid_to` set), DELETE, no change, the sensitive filter, a prompt-injection text that produces no instructions as facts, and a rollback that leaves no partial writes.
- **Note:** ✅ Handler `ExtractionBatchReadyExtraction` + `ExtractionProcessor` (Infrastructure/Extraction), rules in Core (`FactDecisionRules`, `FactCandidate`, `PromptInjectionGuard`, `ExtractionPreFilter`), the transactional part in `FactWriteCycle`, which `FactWriter.AddExplicitAsync` now uses too (explicit facts get UPDATE/DELETE; values compare case-insensitively, keys are normalized to snake_case). Prompts `extraction.v1.md` / `consolidation.v1.md` are embedded resources (`PromptLibrary`). No migration was needed. Budget: Wolverine `ScheduleRetryIndefinitely(Extraction:BudgetRetryDelay)` works on the partitioned durable local queues (tested with a 1 s delay). Expiry publishes `MemoryChanged(Expiry)` per guest. Surprises: Wolverine opens the handler's transaction before the handler body, so the model calls run inside an idle transaction (no locks; risk #11); a batch whose guest was merged before extraction is left `pending` (T4.5 should release it to the target); the real gpt-5-nano smoke run accepted the strict schema but produced near-duplicates and copied the prompt's example wording (risk #5, for T2.6). Rejected candidates are dropped, not stored as `rejected` rows.

### T2.5: Memory API endpoints
- **Do:**
  - `GET`, `POST` and `DELETE /v1/guests/{guestRef}/facts` and `POST /v1/guests/{guestRef}/search`, with scopes enforced.
  - Explicit facts added via POST go through the same write cycle, with source `explicit`.
- **Accept:** integration tests for each endpoint, including tenant isolation.
- **Note:** explicit writes go through the Core `IFactWriter` (`FactWriter` in Infrastructure): one transaction per change under a `SELECT ... FOR UPDATE` lock on the guest row, with the fact, its `fact_audit` row (actor `api/{client name}`) and `MemoryChanged` (new member `MemoryChangeSource.Explicit`). DELETE is a privacy forget through `MemoryFact.Erase`, and it also clears the `before`/`after` snapshots of the fact's earlier audit rows, otherwise the ADD row would still hold the forgotten text. Guests are looked up read-only through the new `IGuestFinder` (404, never created). Explicit facts pass the consent gate and a keyword guard for sensitive categories (`SensitiveCategories` in Core) before anything is stored. Scopes `memory:read` and `memory:write` are new; `create-api-key` grants them through `ApiScopes.All` (all scopes by default, or `--scope memory:read`). The API now registers `AddMemorithAi`; the AppHost doesn't forward `Ai:Providers:openai:ApiKey` to the API yet, so a local run needs the key in the API's own configuration for add and search (503 otherwise). `ApiTestHost` swaps in `FakeAiRoleResolver`. jsonb normalizes snapshot spacing (`"status": "erased"`), so tests parse audit JSON instead of matching strings.

### T2.6: Extraction evaluation harness
- **Read:** llm-cost-analysis §8, project plan P2 exit criterion.
- **Do:**
  - A golden-set format in `tests/Memorith.Evaluation/golden/extraction/*.json`: input signals, existing facts and expected facts.
  - About 100 cases drafted from realistic shopper conversations.
  - Command `evaluation extraction --model <id>`, which reports precision, recall, tokens and $ per 1,000 guests.
- **Accept:** a report for gpt-5-nano and gpt-5-mini is saved in `docs/evaluation/extraction-<date>.md`, with the model choice recorded in ADR-0004's notes.
- **Note:** ✅ 102 golden cases ([README](../../tests/Memorith.Evaluation/golden/extraction/README.md)), `extraction` command running the production path in memory (`ExtractionCaseRunner`; scoring unit-tested in `Memorith.Evaluation.Tests`), report [extraction-2026-11-06.md](../evaluation/extraction-2026-11-06.md). nano fails recall (0.59–0.68), so `Extraction` defaults to **gpt-5-mini** with the new default prompt **`extraction.v2`** (P 0.84, R 0.90–0.94, no sensitive/injection leak); about $0.33 spent. Open: gift-recipient tastes stored under plain subjects (needs a schema field, `extraction.v3`), and keyword-guard gaps (`surgery`, `injury`, `migraine`, `hearing aid`, `maternity`).

### T2.8: `extraction.v3`: who a fact is about
- **Why:** in T2.6, gpt-5-mini with v2 turned a gift recipient's taste ("my wife prefers rose") into the shopper's own fact. This caused most of v2's false positives and all of its violations; two prompt-only attempts did not fix it.
- **Do:**
  - Add a field to the extraction schema saying who the fact is about (`self` / `other`, with an optional relation such as `partner` or `child`) in a new `extraction.v3.md`.
  - Facts about others are either dropped or stored as gifting context (`gifting_for`), not as shopper preferences, so the profile builder (T3.1) never reads them as the shopper's taste.
- **Accept:** the T2.6 harness shows no gifting violations on mini v3 and precision ≥ 0.85 overall, with recall not lower than v2's.

### T2.9: Hold-out golden set
- **Do:** write 30–50 new cases that were never used for prompt tuning, in `golden/extraction-holdout/`, and run the chosen configuration on them.
- **Accept:** the hold-out results are added to the evaluation report. Before the P2 review, the tuned set's numbers are confirmed within run-to-run noise (±0.03), or the gap is explained.

### T2.7: Admin guest explorer v0 (read-only, development only)
- **Do:**
  - A minimal `Memorith.Admin` page that searches a guest by ref and lists active facts with their provenance.
  - Available only when `ASPNETCORE_ENVIRONMENT=Development` (authentication comes in T3b.1).
- **Accept:** the bUnit test renders facts; the page returns 404 outside Development.
- **Note from T3b.1:** authentication now exists, and every Admin page requires a signed-in staff role (fallback policy). Keep that for this page too (no `[AllowAnonymous]`); sign in locally with an account from `seed-admin` or the AppHost `admin-password` parameter.

---

## P3: Recommendations

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T3.1 | Guest profile builder | T2.4, T1.3 | E | ✅ |
| T3.2 | Recommendation engine library | T1.3 | E | ✅ |
| T3.3 | Co-purchase and popular items jobs | T2.2, T1.3 | E | ✅ |
| T3.4 | Session warm-up handler | T3.1, T3.2, T0.6 | — | ✅ |
| T3.5 | Recommendations endpoint | T3.2, T0.6 | — | ✅ |
| T3.6 | Optional per-slot LLM rerank | T3.4, T3.5 | — | ⬜ |
| T3.7 | Offline evaluation and latency test | T3.5 | — | ⬜ |

### T3.1: Guest profile builder
- **Read:** architecture document §5.1, ADR-0011.
- **Do:**
  - `guest_profile` (`halfvec(512)`).
  - A `MemoryChanged` handler that builds the profile text, embeds it, derives `filters` and `top_affinities`, and computes `profile_hash`.
  - Skip the embedding when the hash is unchanged.
- **Accept:** an unchanged memory makes zero embedding calls; a new exclusion fact shows up in `filters`.
- **Note from T3.2:** the engine's input is `Memorith.Core.Recommendations.GuestProfile`; the profile builder must produce exactly what it needs (architecture §5.1):
  - `Embedding` (512 floats; empty when not yet computed) and `ProfileHash`.
  - `Filters.Exclusions`: `(Field, Value, FactId?)`, where the field is `brand`, `category`, `sku` or a **filterable** attribute name (`Catalog:FilterableAttributes`); exclusions on other attributes are ignored. Values match whole, trimmed, case-insensitive.
  - `Filters.Budget` (`Min`/`Max`/`Currency`), `Filters.Sizes` (`Value`, optional `Category`), `Filters.AlreadyBought` (SKUs).
  - `TopAffinities`: `(Field, Value, Score 0..1, Origin Behaviour|Fact, Label?, FactId?)`, with the same fields plus `priceBand` (keys as written by `PriceBands.For`, e.g. `25-50`, `250+`). Scores must be normalized to 0..1 by the builder (decayed aggregates have no fixed scale). `Label` is what the explanation shows for a fact ("Because you prefer {Label}"). Keep about 20.
- **Done:** ✅ `guest_profile` (migration `AddGuestProfile`, `halfvec(512)` via Pgvector's `HalfVector`, which Pgvector.EntityFrameworkCore 0.3 maps natively), `MemoryChangedProfileUpdate` → `GuestProfileBuilder` (Infrastructure/Profiles, `Recommendation:Profile`), pure composition in `GuestProfileComposer` + `BudgetParser` (Core.Recommendations), read side `IGuestProfileStore` (Core.Recommendations, registered with persistence) for T3.4/T3.5/T3b.4; architecture §5.1 has the rules. Surprises: decayed aggregates normalized at build time made `profile_hash` drift between rebuilds, so behaviour scores are decayed to the guest's latest behaviour instead; negative facts are kept out of the embedded text (embeddings ignore negation), so a new exclusion changes filters without a new embedding; the deferred-embedding retry uses a timer table (`embedding_due_at`) and a new `GuestProfileRefreshDue` message, like the batch timer; `Label` is left null (the product's own spelling of the value reads better than the fact's lower-case value). Infrastructure now references Core.Recommendations. `FakeEmbeddingGenerator.Throw(...)` scripts failures. For T4.5: a merge already publishes `MemoryChanged(Merge)` for the target, so its profile is rebuilt; the merged-away source keeps its stale `guest_profile` until it gets a `MemoryChanged` (the builder then removes it), so the merge should publish one for the source too or delete the row. `GuestErased` handling is not done (the row cascades when the guest row is deleted).

### T3.2: Recommendation engine library
- **Read:** architecture document §5.2–5.3, diagram 12.
- **Do:** in `Memorith.Core.Recommendations`, pure logic behind interfaces (no ASP.NET or worker dependencies):
  - Candidate providers: vector, co-purchase and category.
  - Hard filters, each filtered-out item carrying a **reason**.
  - Weighted scoring that returns a per-item **score breakdown**.
  - Template explanations.
  - Per-tenant and per-slot weights from config.
  - The result model includes the breakdown and the filtered-out items, because the playground (T3b.4) needs them.
- **Accept:** unit tests for each filter and the scoring maths; snapshot tests of explanations; a benchmark (BenchmarkDotNet, MIT) shows the engine without I/O under 5 ms for 200 candidates.
- **Done:** `RecommendationEngine` + `RecommendationPipeline` (I/O-free part), `ICandidateProvider` (+ in-memory doubles in `Memorith.TestKit/Recommendations`), `IRecommendationReranker` hook, `Recommendations` options resolved per tenant/slot; benchmark in `tests/Memorith.Recommendations.Benchmarks` (200 candidates, 512-dim, local Windows dev box: pipeline 0.17 ms, pipeline with in-engine cosine 0.27 ms, whole engine with in-memory providers 0.15 ms, ~110–125 KB allocated; target was 5 ms). Surprise: co-purchase weights from T3.3 are already 0..1, so only popularity is normalized per request; candidates dedupe by SKU, the key T3.3's stores use.

### T3.3: Co-purchase and popular items jobs
- **Do:** scheduled jobs that compute `co_purchase` from ORDER signals and `popular_items` per tenant, globally and per category.
- **Accept:** integration tests on seeded orders.
- **Note:** `RecommendationDataJobs` (Infrastructure, architecture §5.6) replaces each tenant's `co_purchase` (SKU-keyed, both directions, cosine weight, `MinSupport`, top-N, oversized baskets skipped) and `popular_items` (`global` + `category:{key}`, decayed ORDER/ADD/VIEW weights, active catalog products only) in one transaction per table, with set-based SQL, behind a per-tenant advisory lock; role `Recommendation:Jobs:Enabled` (all tenants unless `Tenants` is set), CLI `compute-reco-data [--tenant <name>]`. **For T3.2/T3.4/T3.5:** the read side is `ICoPurchaseStore` / `IPopularItemsStore` in `Memorith.Core.RecommendationData` (registered by `AddMemorithPersistence`, scoped, tenant-filtered); T3.2's co-purchase candidate provider should be a thin adapter over `ICoPurchaseStore.GetNeighboursAsync(tenantId, skus, limit)` (the guest's recent orders from `filters`/aggregates, or the PDP context SKU), and the cold-start/degraded fallback reads `IPopularItemsStore.GetAsync(tenantId, PopularScope.Global | PopularScope.ForCategory(topCategory), limit)`. Category scopes use the same key normalization as category affinities, so top affinities map straight to scopes.

### T3.4: Session warm-up handler
- **Do:**
  - A `SessionStarted` handler in the Recommendation role: load the profile, run the engine for each configured slot, and write to HybridCache with a sliding TTL.
  - Skip the work if a fresh entry already exists.
- **Accept:** integration tests: after `SessionStarted` the cache has an entry for each slot; a second `SessionStarted` within the TTL doesn't recompute.
- **Done:** ✅ `SessionStartedWarmUp` → `SessionWarmUp` (Infrastructure/Recommendations, `Recommendation:WarmUp:Enabled`, slots from `Recommendation:Session:Slots`) over the shared `RecommendationSessionCache`; entries `t:{tenant}:reco:{guestId:N}:{slot}:{profileHash}` hold SKUs + scores + explanation key/args only. Surprise: HybridCache has no sliding expiry (it writes L2 with an absolute expiry, so `PostgresDistributedCache`'s sliding support is never reached); the sliding TTL is a rewrite on a hit older than `RefreshAfter` (5 min), which works for every L2, plus a `MaxAge` (24 h) cap. The engine runs its providers in parallel, so each DB provider uses its own DI scope (a `DbContext` is not thread-safe).

### T3.5: Recommendations endpoint
- **Do:**
  - `GET /v1/recommendations/{guestRef}?slot&limit&context`: L1/L2 lookup; on a miss, an inline engine run that writes to the cache.
  - A live stock/price filter, blending in co-purchase neighbours of the `context` product.
  - Falls back to `popular_items` when there is no profile, and while the database is degraded.
  - Response contract documented in OpenAPI and shared with the Personalize sample (T4.4).
- **Accept:** integration tests cover hit, miss, no-profile and out-of-stock removal. The endpoint never calls an `IChatClient` (asserted).
- **Done:** ✅ `RecommendationReader` (Infrastructure) + `RecommendationsEndpoints` (scope `recommendations:read`, granted by `create-api-key` by default, rate limit `RateLimiting:Recommendations`); `source` = cache / computed / popular, plus `degraded`. An unknown guestRef gets popular items (200), not 404, and is never created. Context neighbours are blended at response time, so the cached slot list stays reusable across pages. Measured in the integration test (Debug, in-process host, Testcontainers Postgres on Docker Desktop, 200 products): cold miss p50 50 ms / p95 61 ms, hit p50 25 ms / p95 35 ms. Inline runs never rerank (`Rerank = false`), whatever the slot says.

### T3.6: Optional per-slot LLM rerank
- **Do:**
  - The `Rerank` role, used only for slots in `Ai:Roles:Rerank:EnabledSlots` and only during warm-up or an inline miss.
  - Cached by the hash of profile plus candidates.
  - Falls back to engine order on timeout or budget exhaustion.
- **Accept:** with rerank disabled there are zero chat calls; with it enabled, the second identical request is served from the cache.
- **Note from T3.4/T3.5:** the hook is wired: `AddMemorithRecommendations` builds the engine with any registered `IRecommendationReranker`, so registering one in the Workers (not the API) is enough. Warm-up passes `Rerank = null` (slot setting `Recommendations:...:Rerank:Enabled` decides); the read path's inline miss passes `Rerank = false` because CLAUDE.md forbids an LLM call on the read path. If inline-miss rerank is still wanted, that needs a new ADR first. A reranked list is stored with `Reranked = true` and the read path keeps its order (unless a `context` blend reorders it).

### T3.7: Offline evaluation and latency test
- **Do:**
  - `evaluation recommendations`: precision@k and NDCG@k on held-out orders, compared with a popular-in-category baseline.
  - A k6 script in `tests/load/recommendations.js`.
- **Accept:** the report is saved in `docs/evaluation/`. Locally, p95 is under 100 ms when warm and under 150 ms on a cold miss.

---

## P3b: Admin panel

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T3b.1 | Admin authentication and roles | T0.4 | F | ✅ |
| T3b.2 | Access log and PII masking | T3b.1 | — | ⬜ |
| T3b.3 | Guest explorer (complete) | T3b.2, T2.7 | G | ⬜ |
| T3b.4 | Recommendation playground | T3b.2, T3.5 | G | ⬜ |
| T3b.5 | Extraction playground and personas | T3b.2, T2.4 | G | ⬜ |
| T3b.6 | Ops overview | T3b.1, T0.7 | G | ⬜ |

### T3b.1: Admin authentication and roles
- **Read:** ADR-0012, ADR-0013, architecture document §10.3–10.4.
- **Do:**
  - ASP.NET Core Identity with its own `AdminIdentityDbContext` in schema `admin_identity`, with separate migrations.
  - Roles: Viewer, Editor, PrivacyOfficer, Admin.
  - Lockout, optional TOTP, password policy from config, and the `seed-admin` command.
  - SQL migration that creates the DB roles `memorith_app` (no access to `admin_identity`) and `memorith_admin` (read-only on shopper tables, plus the specific write grants admin actions need).
  - Optional OpenID Connect behind `Admin:Sso:Enabled`.
- **Accept:**
  - Tests: lockout after N failures; a Viewer can't reach Editor pages.
  - An integration test proves `memorith_app` can't `SELECT` from `admin_identity.*`.
- **Done:** identity lives only in `src/Memorith.Admin/Identity` (architecture test: Api, Workers, Infrastructure and Core don't reference it); its migrations run through `Memorith.Admin migrate`, the AppHost's `admin-migrator` resource (after `migrator`; optional first admin from the `admin-password` parameter). Policies `CanView` (any staff role, also the fallback policy), `CanEdit`, `CanErase`, `CanAdminister`; roles don't imply each other. DB roles are `NOLOGIN` groups from the Memorith migration `AddDatabaseRoles` plus the admin migration `AddAdminIdentityGrants`. Surprise: a minimal-API POST with no form parameters doesn't enforce antiforgery even with the metadata, so `/account/logout` validates the token itself; and `ServiceDefaults` health endpoints now `AllowAnonymous()`, or the fallback policy would hide them from probes.

### T3b.2: Access log and PII masking
- **Do:**
  - `admin_access_log`, written by an `IAdminAudit` service (append-only).
  - A masking helper applied according to role.
  - A Blazor base component that logs every load of a guest's data.
- **Accept:** opening a guest page as a Viewer writes a log row and shows masked identifiers.
- **Note from T3b.1:** grant `INSERT` (only) on `admin_access_log` to `memorith_admin` in the same migration. Use `AdminPolicies` and `AdminRoles` from `Memorith.Admin.Identity`; unmasked view = `CanEdit`. Every page already requires a staff role (fallback policy), so mark only deliberately public pages `[AllowAnonymous]`. When T3b.3 writes facts through the outbox, `memorith_admin` also needs `INSERT` on the Wolverine outbox tables (created at worker startup, so grant them where that schema is provisioned).

### T3b.3: Guest explorer (complete)
- **Read:** architecture document §10.1.
- **Do:**
  - Search: CDP guest ref, browser ID, OrderCloud user ID, or email (hashed before lookup).
  - Tabs: Active facts, Timeline (superseded, expired, audit), Provenance, Aggregates, Profile filters, CDP traits.
  - Actions: add or delete a fact through the write cycle (Editor); erasure button (PrivacyOfficer, wired up in T5.1).
- **Accept:** bUnit tests for each tab; an action writes both `fact_audit` and `admin_access_log`.

### T3b.4: Recommendation playground
- **Read:** architecture document §10.1–10.2, diagram 19.
- **Do:**
  - Pick a guest or persona, a slot and a context product; override weights and rerank.
  - Run the engine with a **read-only unit of work** and a **no-op publisher and cache**.
  - Show the ranked list with its score breakdown, the filtered-out items with reasons, explanations, latency, and tokens/$.
  - Side-by-side comparison of two configurations.
  - LLM calls use the `Playground` role tag.
- **Accept:** a **dry-run guarantee test** runs the playground on a real guest and asserts that row counts in every shopper table, the cache and the outbox are unchanged, and that exactly one `admin_access_log` row was added.
- **Note from T3.4/T3.5:** call `IRecommendationEngine` directly (it writes nothing), not `RecommendationSessionCache` or `RecommendationReader` (they write the session cache and popular-list cache). The DB providers (`AddMemorithRecommendations`) are read-only and open their own scopes; `IProductSnapshotLoader` and `IGuestProfileStore` are the read helpers.

### T3b.5: Extraction playground and personas
- **Do:**
  - Paste text and run extraction against a guest or persona in dry-run mode, showing candidates and the ADD/UPDATE/DELETE decisions.
  - Compare models, with cost per call.
  - "Save to golden set" exports a case file.
  - Personas: create from facts or a transcript, or clone an anonymized real profile; stored as `is_synthetic` guests and excluded from CDP sync and metrics.
- **Accept:** the dry-run guarantee test, as in T3b.4. Personas never appear in CDP sync queries (asserted).

### T3b.6: Ops overview
- **Do:** one page showing LLM tokens and $ by role and tenant (from the metrics store, or aggregated tables if there's no metrics backend locally), queue lag, cache hit ratio, CDP sync errors and budget-guard status, with links to the Aspire dashboard or Grafana.
- **Accept:** the page renders with seeded metric data.

---

## P4: Sitecore integration

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T4.1 | Sitecore CDP REST client | T0.2 | H | 🚫 B4 |
| T4.2 | CDP Sync Worker | T4.1, T2.4 | — | 🚫 B4 |
| T4.3 | Head integration sample (Next.js) | T2.1, T3.5 | H | ⬜ |
| T4.4 | Personalize Connection sample + webhook | T3.5 | H | 🚫 B4 |
| T4.5 | Identity merge | T2.2, T2.4, T3.1 | — | ⬜ |
| T4.6 | CDP batch export backfill | T4.1, T2.1 | — | 🚫 B4 |
| T4.7 | Sitecore OrderCloud order webhook | T2.1 | H | 🚫 B5 |

### T4.1: Sitecore CDP REST client
- **Do:**
  - `Memorith.Connectors.Sitecore`: authentication, guest lookup by ref or identifier, upsert and delete of the guest data extension, and rate limiting with 429 backoff (`Microsoft.Extensions.Http.Resilience`).
  - **Check the current CDP REST API docs first**, and record the extension key and type limits in the architecture risks table.
- **Accept:** contract tests against recorded responses (WireMock.Net, Apache-2.0), plus a manual sandbox check.

### T4.2: CDP Sync Worker
- **Read:** architecture document §6.2, diagram 14.
- **Do:** a `MemoryChanged` handler that projects facts to `sm_*` traits (configurable set), compares with `cdp_sync_state` and upserts. Synthetic guests are skipped.
- **Accept:** unchanged traits cause zero CDP calls; a 429 is retried; a sandbox guest shows the traits.

### T4.3: Head integration sample (Next.js)
- **Do:**
  - `samples/head-integration`: a Next.js route handler and middleware that forward Cloud SDK events server-side to `POST /v1/events`, and a component that renders `GET /v1/recommendations`.
  - The API key stays server-side only.
- **Accept:** `npm run build` passes; the README explains how to wire it into a SitecoreAI head.

### T4.4: Personalize Connection sample + webhook
- **Do:**
  - `samples/personalize/`: the Connection definition, a decision model and a programmable node script that maps the response to offers, with step-by-step setup docs.
  - `POST /v1/webhooks/personalize` with shared-secret verification; it triggers a profile refresh.
  - **Check the current Personalize Connection docs**, including timeouts and auth options.
- **Accept:** in the sandbox, an experience shows Memorith recommendations.

### T4.5: Identity merge
- **Read:** architecture document §6.4, diagram 15.
- **Do:**
  - An `IdentityLinked` handler: merge the anonymous guest into the known one, consolidate facts through the write cycle with provenance kept, sum aggregates, release any `OnReturn` pending batches, and rebuild the profile.
  - Set `merged_into` on the anonymous guest.
- **Accept:** integration tests cover merge with conflicting facts, a repeated merge (idempotent), and the release of pending batches.
- **Note from T2.2:** the basic merge already exists (`IngestionProcessor.HandleIdentityLinkedAsync`/`MergeAsync`): `merged_into`, links, signals, summed aggregates, `guest_activity`, batches (moved, closed or released) and `MemoryChanged(Merge)`. What's left here is the fact consolidation (hook comment in `MergeAsync`), the profile rebuild, and deciding about the source's `consent` rows.
- **Note from T2.4:** consolidate facts with `FactWriteCycle` (it takes the guest lock and applies `FactDecisionRules`). An `ExtractionBatchReady` whose guest was merged away before extraction leaves its signals `pending` (outcome `guest_merged`); the merge already moves `ready` batches to the target but doesn't republish them, so re-publish `ExtractionBatchReady` for moved `ready` batches with pending signals.

### T4.6: CDP batch export backfill
- **Do:** a job that reads the CDP batch export (check the format in its docs), maps it to signals with `source=cdp_export` and ingests them through the normal pipeline. It can be resumed.
- **Accept:** re-running the same export creates no duplicates.

### T4.7: Sitecore OrderCloud order webhook
- **Do:** `POST /v1/webhooks/ordercloud`, with signature verification as per the OrderCloud docs; order submit and status events are mapped to ORDER signals.
- **Accept:** an invalid signature returns 401; a recorded payload produces an ORDER signal.

---

## P5: Production hardening

| ID | Task | Depends on | Group | Status |
|---|---|---|---|---|
| T5.1 | GDPR erasure flow | T4.2, T3b.3 | I | ⬜ |
| T5.2 | Retention jobs | T2.3 | I | ⬜ |
| T5.3 | Security hardening | T2.1, T4.7 | I | ⬜ |
| T5.4 | Brokers, Helm chart, KEDA, Compose | T0.5, T0.3 | I | ⬜ |
| T5.5 | Observability dashboards and alerts | T0.7 | I | ⬜ |
| T5.6 | Load tests and L2 comparison | T3.7, T5.4 | — | ⬜ |
| T5.7 | Runbooks | T5.4 | — | ⬜ |

- **T5.1 GDPR erasure flow** (architecture document §13, diagram 18):
  - `POST /v1/guests/{guestRef}/erase` returns 202 and a status URL.
  - A `GuestErased` handler in every role deletes facts, signals, the profile, embeddings and cache entries, and removes the CDP data extension.
  - A tombstone without PII is kept.
  - **Accept:** after erasure, no table contains the guest's PII, verified by a test that scans every table; the CDP delete is called.
- **T5.2 Retention jobs:** TTLs per signal kind and fact type, plus `OnReturn` pending text. Drop old `signal` partitions. **Accept:** time-travel tests with a fake clock.
- **T5.3 Security hardening:** API key scopes reviewed, webhook signatures everywhere, rate limiting shared through Valkey when enabled, security headers on Admin. **Accept:** tests for each.
- **T5.4 Brokers, Helm chart, KEDA, Compose:**
  - Implement the RabbitMQ and Azure Service Bus transports from T0.5.
  - `deploy/helm`: API with HPA; Workers per role with KEDA; Admin behind an internal ingress only; optional Valkey.
  - `deploy/compose` generated with `aspire publish`, then reviewed.
  - **Accept:** `helm lint` and `helm template` pass; installation on kind/k3d passes the readiness checks.
- **T5.5 Observability dashboards and alerts:** Grafana dashboards as JSON covering the metrics in architecture document §14, plus alerts for budget, queue lag, recommendation p95 and CDP sync errors. **Accept:** dashboards import cleanly.
- **T5.6 Load tests and L2 comparison:** k6 against the quality targets in architecture document §1, with Postgres L2 and with Valkey L2. **Accept:** results in `docs/evaluation/load-<date>.md`, and the "When to turn on Valkey" thresholds confirmed or adjusted.
- **T5.7 Runbooks:** `docs/runbooks/` covering deploy, rollback, changing the LLM provider or model, re-embedding, erasure requests and budget exhaustion.

---

## P6: Sitecore OrderCloud connector

| ID | Task | Depends on | Status |
|---|---|---|---|
| T6.1 | `OrderCloudCatalogSource` (Products, PriceSchedules, Inventory; incremental sync; product-change webhooks) using the OrderCloud .NET SDK | T1.3 | 🚫 B5 |
| T6.2 | OrderCloud user ID as an identity link, and login mapped to IDENTITY | T4.5 | 🚫 B5 |

**Accept:** switching `Catalog:Source` from `json` to `ordercloud` is a configuration change, and the T1.4 relevance check still passes.

## P7 (future): Sitecore Marketplace app

| ID | Task | Depends on | Status |
|---|---|---|---|
| T7.1 | Read-only `GET /admin/v1/guests/{guestRef}`, with app credentials scoped per tenant and access logging | T3b.2 | 🚫 B8 |
| T7.2 | `samples/marketplace-app`: Next.js with the Sitecore Marketplace SDK, showing guest facts and traits inside the SitecoreAI portal (check the current SDK docs) | T7.1 | 🚫 B8 |

---

## What can run in parallel

```
T0.1 → T0.2 ─┬─ A: T0.3, T0.4, T0.7, T0.8
             └─ after T0.4 ── B: T0.5, T0.6
P1:             T1.1 → T1.2 / T1.3 → T1.4
P2:  D: T2.1, T2.3  → T2.2 → T2.4 → T2.6 ; T2.5, T2.7 after T2.3
P3:  E: T3.1, T3.2, T3.3 → T3.4, T3.5 → T3.6, T3.7
P3b: F: T3b.1 (can start right after T0.4) → T3b.2 → G: T3b.3–T3b.6
P4:  H: T4.1, T4.3, T4.4, T4.7 ; T4.5 any time after T3.1
P5:  I: T5.1–T5.5 → T5.6 → T5.7
```

When several agents run at once, give each one its own git worktree. Merge in dependency order, and re-run `dotnet test` after each merge.
