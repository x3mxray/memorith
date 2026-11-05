# ADR-0004: Model roles with cheap defaults

- Status: Proposed
- Date: 2026-11-05

## Context
Fact extraction should be cheap, and inference (rerank and explanations) should be cheap and fast. Different jobs have different quality and latency needs.

## Decision
Define four **roles**, each mapped in configuration to a provider and model:

| Role | Default (OpenAI) | Used by |
|---|---|---|
| `Extraction` | gpt-5-nano (gpt-5-mini if nano fails the golden set) | Extraction Worker |
| `Consolidation` | gpt-5-nano | Extraction Worker (ambiguous ADD/UPDATE/DELETE decisions only) |
| `Rerank` | gpt-5-nano | Recommendation Builder, opt-in per slot (off by default) |
| `Embedding` | `text-embedding-3-small` (512 dims) | facts, products, profiles |

The exact model IDs are chosen at implementation time as the cheapest that pass the golden test set. No LLM runs on the request path. gpt-5 models must run with minimal reasoning effort, because reasoning tokens are billed as output. Cost estimates are in [llm-cost-analysis.md](../llm-cost-analysis.md).

## Consequences
- Cost grows with the volume of text signals, not with page views.
- Embeddings store the model name, so changing it means a background re-embed.
