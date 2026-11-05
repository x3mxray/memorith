# ADR-0011: Lazy, session-scoped recommendations

- Status: Proposed (supersedes [ADR-0009](0009-precomputed-recommendations.md))
- Date: 2026-11-05

## Context
ADR-0009 kept a precomputed snapshot for every guest and slot. It rebuilt snapshots on every memory change and every catalog change. At about 3M active guests, this means:
- **About 24 GB of cache RAM**, mostly for guests who never return.
- **Catalog changes fanning out to millions of rebuilds.** With LLM rerank enabled, that's about $3,700 per catalog event, even with gpt-5-nano.

The numbers are in [llm-cost-analysis.md](../llm-cost-analysis.md).

## Decision
1. **Keep the profile, not the list.** On `MemoryChanged`, the Recommendation Builder updates only `guest_profile`: a `halfvec(512)` profile embedding plus structured filters, about 1 KB per guest.
2. **Warm up when a session starts.** `SessionStarted` (the first signal of a session) triggers an asynchronous computation: candidates, hard filters, scoring and template explanations. The lists go into the session cache ([ADR-0006](0006-hybrid-cache-valkey-optional.md)) with a sliding TTL (default 30 min).
3. **Compute inline on a miss.** The Memory API runs the same engine (`Memorith.Core.Recommendations`, ≈ 20–60 ms, no LLM), applies live stock and price filters and responds. Guests with no profile get popular or category items.
4. **No catalog fan-out.** `CatalogChanged` updates products and embeddings only. Freshness comes from the live filters plus the TTL.
5. **Template explanations by default.** LLM rerank is opt-in per slot (`Ai:Roles:Rerank:EnabledSlots`), runs only for live sessions, and is cached by the hash of profile plus candidates.
6. **Offline channels** (email, push) are computed in batch for the targeted segment only, at send time.

## Consequences
- Cache size grows with concurrent sessions (≈ 0.5 GB at 60k), not with total guests. Dormant guests cost about 1 KB of Postgres storage each, and no compute.
- Cold misses cost about 20–60 ms extra and read from Postgres (replicas). The cold-miss target is p95 < 150 ms.
- Product vector search runs per session, not per guest per change. HNSW index size and read replicas must be sized for peak session starts.
- LLM rerank cost is bounded by `sessions × opted-in slots × cache misses`, and is zero by default.
