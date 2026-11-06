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

## Notes

### 2026-11-06: model choice from the extraction golden set (T2.6)
- The golden set (102 cases, two runs per configuration) was run through the production extraction path: [extraction-2026-11-06.md](../evaluation/extraction-2026-11-06.md).
- **gpt-5-nano fails it** for `Extraction`: recall 0.59–0.68 against the proposed 0.75, with either prompt. So, as this ADR provides, **`Extraction` uses gpt-5-mini** (with prompt `extraction.v2`): precision 0.84, recall 0.90–0.94, about $0.00036 per golden batch and $0.14–0.41 per 1,000 monthly active guests a month. This applies the decision; it does not change it.
- `Consolidation`, `Rerank` and `Playground` stay on gpt-5-nano. Consolidation ran in only 0–2 of 101 batches, too few to measure; revisit with more existing-fact cases.
- Minimal reasoning effort produced 0 reasoning tokens on both models.
