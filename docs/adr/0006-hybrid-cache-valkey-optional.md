# ADR-0006: HybridCache with Postgres as the default shared cache; Valkey optional

- Status: Proposed (replaces the earlier "Valkey for caching" draft)
- Date: 2026-11-05

## Context
With lazy, session-scoped recommendations ([ADR-0011](0011-lazy-session-recommendations.md)), only three things need a cache:
1. Recommendation lists for each live session.
2. Rate-limit counters shared across API pods.
3. Idempotency checks for incoming events.

None of these is a system of record. A required Redis-compatible server adds a service to every install, including the local Windows setup. Redis 7.4+ is also no longer BSD-licensed.

## Decision
- Use **.NET HybridCache** (`Microsoft.Extensions.Caching.Hybrid`, MIT):
  - **L1:** in-memory on each pod.
  - **L2:** any `IDistributedCache`. Two-tier caching and stampede protection come built in.
- **Default L2: a PostgreSQL UNLOGGED table** (`cache_entry`). It has cheap writes, a lookup by primary key takes about 1–3 ms, and expired rows are cleaned up periodically. Losing it on a crash is harmless.
- **Optional L2: Valkey** (BSD-3) through `StackExchange.Redis` (MIT). It is enabled by configuration for large installs: more than about 10 API pods, more than about 2,000 recommendation requests/s, or rate limits that must be shared. Managed options include AWS ElastiCache for Valkey and Google Memorystore for Valkey.
- **Idempotency** comes from a unique `(tenant_id, event_id)` key on `signal`, not from the cache.
- **Rate limiting** uses the ASP.NET Core rate limiter per pod by default, and is shared across pods only when Valkey is enabled.

## Consequences
- The minimal install is the app plus PostgreSQL, locally and in small production setups.
- The cache only ever holds data that can be rebuilt. Losing it causes extra inline computation, never data loss.
- Switching L2 is a configuration change. Integration tests cover both L2 options.
