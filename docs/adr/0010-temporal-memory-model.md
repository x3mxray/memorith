# ADR-0010: Time-ranged facts and the ADD / UPDATE / DELETE / no-change write cycle

- Status: Proposed
- Date: 2026-11-05

## Context
Shopper preferences change over time. Naively appending facts produces duplicates and contradictions, and naively overwriting them loses history and explainability.

## Decision
Facts are atomic and typed, with `valid_from` / `valid_to` / `expires_at`, a confidence score, and provenance links to their source signals. Each extraction batch runs a write cycle based on Mem0 (Apache-2.0):
1. Embed the candidates.
2. Find similar active facts.
3. Decide ADD, UPDATE (supersede the old fact), DELETE (contradiction) or no change. Exact matches are decided by rules; ambiguous cases go to the LLM.

Every change writes a `fact_audit` row.

## Consequences
- The memory can answer both "what is true now" and "what did we believe then, and why".
- Superseded facts take up storage, so retention jobs prune them after a configurable period.
