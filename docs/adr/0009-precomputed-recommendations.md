# ADR-0009: Precomputed recommendations; no LLM on the request path

- Status: Superseded by [ADR-0011](0011-lazy-session-recommendations.md)
- Date: 2026-11-05

## Context
Personalize Connections and page rendering need predictable low latency (target p95 < 100 ms) at high traffic, while LLM calls are slow and costly.

## Decision
The Recommendation Builder computes **snapshots per guest and slot** whenever memory or the catalog changes. The API serves them from Valkey, re-checking only stock and price. On a miss it returns a fallback (popular or category items) and triggers a rebuild.

## Consequences
- Latency and cost don't depend on how heavy the model is.
- Snapshots may lag memory by up to the rebuild time (target < 2 minutes).
- Context-specific requests (e.g. the current PDP product) are served by blending the snapshot with precomputed co-purchase neighbours at request time, still without an LLM.
