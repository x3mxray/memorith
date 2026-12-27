# Memorith for Sitecore: LLM and Recommendation Cost Analysis

| | |
|---|---|
| Status | **Draft for review**. The lazy recommendation strategy from §6 is adopted in [ADR-0011](adr/0011-lazy-session-recommendations.md) |
| Date | 2026-11-05; measured extraction numbers added 2026-11-06 (T2.6, §3 and §4); vertical sensitivity and assistant replies added 2026-11-25 (§4); model retirement and replacements added 2026-12-27 (§2) |
| Prices | Indicative list prices per 1M tokens, collected Nov 2026 from public pricing aggregators. **Check them against the providers' official pricing pages before committing to a budget.** |

This document estimates what Memorith will cost in LLM fees and in recommendation storage. It compares candidate models and explains why the recommendation strategy in [solution-architecture.md](architecture/solution-architecture.md) changed from eager snapshots to lazy, session-scoped lists.

---

## 1. Where the money goes

| Cost driver | Component | Grows with | Uses an LLM? |
|---|---|---|---|
| **Fact extraction** | Extraction Worker | Number of *text* batches (chats, reviews, free-text search) | Yes. This is the main LLM cost |
| **Consolidation** (ambiguous ADD/UPDATE/DELETE decisions) | Extraction Worker | About 30 % of extraction batches | Yes, small |
| **Embeddings** (facts, guest profile, products) | Extraction Worker, Catalog Sync Worker | Facts written, catalog changes | Yes, negligible |
| **Rerank and explanations** | Recommendation Builder | **How often recommendations are built** | Optional. Can become the largest cost if it runs eagerly |
| **Assistant replies** (the site's chat, conversation path) | Memory API (`Assistant` role) | Chat turns | Yes, only for tenants that use the assistant endpoint (see §4, vertical sensitivity) |
| **Ask answers** (questions answered from the catalog) | Memory API (`Ask` role) | Questions, and the catalog's size (it is all in the prompt) | Yes, only for tenants that use `POST /v1/ask` (see §4, vertical sensitivity) |
| **Recommendation storage** | Session cache (Postgres UNLOGGED or optional Valkey) | Eager design: all guests. **Adopted design: concurrent sessions only** | No, but uses memory |
| **Recommendation compute** (vector search, filters, scoring) | Recommendation Builder | How often recommendations are built | No. CPU and database load only |

Behaviour signals (views, add-to-cart or shortlist, conversions) **never** reach the LLM; they're aggregated in code. This holds for every vertical pack ([ADR-0015](adr/0015-vertical-packs.md)).

---

## 2. Model price comparison (per 1M tokens, indicative)

### Chat models (extraction, consolidation, rerank)
| Provider / model | Input | Cached input | Output | Notes |
|---|---|---|---|---|
| OpenAI **gpt-5-nano** | $0.05 | $0.005 | $0.40 | **Shut down 2026-12-11.** Cheapest OpenAI option. Must be tested on extraction quality |
| OpenAI **gpt-5-mini** | $0.25 | $0.025 | $2.00 | **Shut down 2026-12-11.** Safer quality for extraction |
| OpenAI **gpt-6-luna** | $0.10 | $0.01 | $0.50 | OpenAI's listed replacement for gpt-5-nano. Default for Consolidation, Rerank and Playground since 2026-12-27 |
| OpenAI **gpt-6.1-terra** | $1.00 | $0.05 | $5.00 | OpenAI's listed replacement for gpt-5-mini. Default for Extraction, Assistant and Ask since 2026-12-27 |
| Google Gemini 2.5 Flash-Lite | $0.10 | — | $0.40 | Older generation; check its retirement date |
| Google Gemini 3.1 Flash-Lite | $0.25 | — | $1.50 | |
| Anthropic Claude Haiku 5.5 | $0.10 | — | $0.50 | Reported by third-party sources for prompts ≤ 100K tokens; verify |
| Anthropic Claude Haiku 4.5 | $1.00 | — | $5.00 | Shown for scale: about 20× nano |
| Self-hosted 7–8B model (e.g. Qwen / Llama on vLLM, 1× L4 / A10 GPU) | fixed | | | Roughly $500–800 per month per GPU in the cloud, plus operations |

- **Batch APIs** (OpenAI, Anthropic) take about 50 % off, but deliver results within up to 24 hours. That suits backfill and reviews, not fresh chat memory.
- **Reasoning tokens:** the gpt-5 family are reasoning models, and their hidden reasoning tokens are billed as **output**. Extraction must run with minimal reasoning effort, or output cost can grow 3–10×. This is the most important configuration detail for cost.
- **The gpt-5-nano and gpt-5-mini shutdown (2026-12-11).** OpenAI retired both models; calls return `404 model_not_found`. The default roles moved on 2026-12-27 to OpenAI's listed replacements: gpt-6.1-terra for Extraction, Assistant and Ask, and gpt-6-luna for Consolidation, Rerank and Playground. These models don't accept `minimal`; their lowest reasoning effort is `none`, which the roles now use (a ping on each used 0 reasoning tokens). Prices are from OpenAI's pricing page (standard tier, short context), checked 2026-12-27.
  - **Effect on this document's figures.** The gpt-5-mini figures below are kept as they were measured. Moving the same traffic to gpt-6.1-terra costs 4× on input and 2.5× on output, so roughly **3–4×** the gpt-5-mini lines (extraction, assistant replies, Ask answers). For example, a full 3,000 / 300 extraction batch costs about $0.0045 uncached on gpt-6.1-terra, against $0.00135 on gpt-5-mini. This hasn't been re-measured.
  - **Cheaper option, not yet evaluated.** gpt-6-luna costs less than gpt-5-mini did. Running Extraction on it needs the golden-set evaluation first, as gpt-5-nano's failed recall bar showed (§4).

### Embedding models
| Model | Price | Notes |
|---|---|---|
| OpenAI text-embedding-3-small | $0.02 (batch $0.01) | Default. Supports reduced `dimensions` (e.g. 512) |
| OpenAI text-embedding-3-large | $0.13 | Not needed for this use case |
| Self-hosted bge-m3 (MIT) | infrastructure only | Only worth it for data residency; API embedding cost is already tiny |

All of these can be plugged in through `Microsoft.Extensions.AI`: OpenAI and Azure OpenAI directly, Anthropic through its official .NET SDK, and Gemini or self-hosted models through OpenAI-compatible endpoints or connectors ([ADR-0003](adr/0003-llm-abstraction.md)).

---

## 3. Cost per operation

**Assumptions for one extraction batch:**
- About 3,000 input tokens: 1,500 for the system prompt and schema (cacheable), 500 for existing facts, 1,000 for the new text.
- About 300 output tokens.
- Minimal reasoning effort.

| Model | Cost per extraction batch | Cost per rerank (3,000 in / 400 out) |
|---|---|---|
| gpt-5-nano (with prompt caching) | **$0.00020** | $0.00031 |
| gpt-5-mini (with prompt caching) | **$0.00101** | $0.00155 |
| Gemini 2.5 Flash-Lite | $0.00042 | $0.00046 |
| Claude Haiku 5.5 | $0.00045 | $0.00050 |
| Claude Haiku 4.5 | $0.00450 | $0.00500 |

Embeddings:
- A guest profile of about 300 tokens costs about **$0.000006**.
- Re-embedding a full catalog of 100k products at about 300 tokens each costs about **$0.60**.

### Measured (T2.6, 2026-11-06)

The extraction golden set (102 cases, [extraction-2026-11-06.md](evaluation/extraction-2026-11-06.md)) measured real calls through the production path, at the same indicative prices. Golden batches hold 1–2 texts, so they are smaller than the 3,000 / 300 assumed above.

| | Estimate (above) | gpt-5-nano, measured | gpt-5-mini, measured |
|---|---|---|---|
| Input tokens per batch | 3,000 (1,500 cached) | 1,713 (1,364 cached) | 1,711 (1,468 cached) |
| Output tokens per batch | 300 | 107 (0 reasoning) | 131 (0 reasoning) |
| Cost per batch (extraction + consolidation + embedding) | $0.00020 / $0.00101 | **$0.000067** | **$0.00036** |
| Consolidation calls | 15–30 % of batches | 0–1 % | 0–2 % |
| Extraction call latency p50 / p95 | — | 1.8 s / 3.3 s | 2.3 s / 3.7 s |

- The `extraction.v2` prompt prefix is about 1,450 tokens and was billed at the cached rate for 75–86 % of all input, against the 50 % assumed.
- Output is the expensive part on gpt-5-mini (output costs 8× input) and came in at less than half the estimate. Production batches of up to 10 texts will produce more output; at the full 3,000 / 300 batch, gpt-5-mini still costs the estimated $0.00102.
- gpt-5-nano failed the golden set's recall bar, so `Extraction` runs **gpt-5-mini** (ADR-0004 notes).

---

## 4. Monthly scenarios: fact extraction

**Assumptions:** 20 % of monthly active guests produce text; each of them produces 2 extraction batches a month; consolidation adds about 15 %.

| Scenario | Monthly active guests | Batches / month | gpt-5-nano | gpt-5-mini | Haiku 5.5 | Claude Haiku 4.5 |
|---|---|---|---|---|---|---|
| S | 100k | 40k | **~$9** | ~$46 | ~$21 | ~$207 |
| M | 1M | 400k | **~$92** | ~$465 | ~$207 | ~$2,070 |
| L | 3M | 1.2M | **~$280** | ~$1,390 | ~$620 | ~$6,200 |

**Conclusion:** at 3M guests, extraction with cheap models costs **hundreds of dollars a month**, not thousands. The model choice matters about 5×; the batching design matters more. Self-hosting doesn't pay off below roughly 10× scenario L, except for data residency.

**Measured (T2.6):** per 1,000 monthly active guests (400 batches a month), gpt-5-mini costs **$0.14** at the measured golden-batch size and **$0.41** at the full 3,000 / 300 batch above; gpt-5-nano costs $0.027. For the chosen model, gpt-5-mini:

| Scenario | Estimate above | Measured batch size | Full-size batch |
|---|---|---|---|
| S (40k batches) | ~$46 | ~$14 | ~$41 |
| M (400k batches) | ~$465 | ~$144 | ~$410 |
| L (1.2M batches) | ~$1,390 | ~$430 | ~$1,230 |

### Vertical sensitivity (added 2026-11-25)
The scenarios above assume a retail site: 20 % of guests produce text, in 2 batches a month. A **travel** site ([ADR-0016](adr/0016-travel-demo-skywings.md)) differs in three ways. These are estimates, to be measured on the travel golden set (T3c.2) and in demo rehearsals (T4d.10).

- **More text.**
  - The path to purchase is long, and chatting is the main way a traveller explains what they want.
  - Assume about **40 %** of guests produce text, which **doubles** the extraction line: gpt-5-mini at full-size batches is ~$80 / ~$820 / ~$2,460 for S / M / L.
- **Batching per chat turn.**
  - The demo runs `Ingestion:Batch:MaxSignals = 1`, so each turn is extracted at once (architecture §4.4).
  - A conversation of 8 turns is then 8 small batches instead of 1 large one. At the measured small-batch cost (~$0.00036 on gpt-5-mini), that is about $0.003 per conversation instead of about $0.001.
  - For production, keep `MaxSignals = 1` only where the site must react within the session. Otherwise close batches at session end.
- **Assistant replies**, when the tenant uses the assistant endpoint.
  - Assume per turn about 2,000 input tokens (about 800 cached: prompt and pack fragment) and 150 output, on gpt-5-mini with minimal reasoning. That is **≈ $0.0006 per turn**.
  - With 20 % of guests chatting, 8 turns each, a month costs **~$100 (S) / ~$1,000 (M) / ~$2,900 (L)**.
  - Together with per-turn extraction, roughly **$0.001 per chat turn**.
  - The daily budget per tenant caps it. On budget exhaustion the assistant falls back to a fixed reply and the turn is still stored.
- **Ask answers** (added 2026-12-10, T4d.11), when the tenant uses `POST /v1/ask`.
  - The whole catalog goes in the prompt. For Skywings' Edge catalog (10 destinations, 48 hotel options, the fields in `appsettings.travel.json`) that is at most about 30,000 characters, so **~8,000 input tokens**, plus ~1,000 of instructions and ~200 output tokens, on gpt-5-mini with minimal reasoning.
  - Uncached that is **≈ $0.0026 per question**. The instructions and the catalog are a stable prefix, so a repeat within the provider's cache window pays the cached rate (a tenth) for them: **≈ $0.0007**.
  - 1,000 questions a day cost about $1–2.60 a day. A larger catalog grows the cost linearly up to `Ask:MaxCatalogChars` (60,000 characters, ~15,000 tokens); beyond that the catalog is cut, and a retrieval step would be needed.
  - The daily budget per tenant caps it; on exhaustion the answer is a fixed fallback.

Plan with the full-size column until production batch sizes are measured.

---

## 5. Why eager snapshots were dropped

The first draft ([ADR-0009](adr/0009-precomputed-recommendations.md), now superseded) rebuilds a snapshot whenever memory or the catalog changes, and keeps every snapshot in Valkey. At 3M guests this has three problems:

### 5.1 Wasted compute and LLM calls
- `MemoryChanged` fires only for *active* guests, so those rebuilds are reasonable.
- **`CatalogChanged` is the real problem.** A price or stock change across a category can invalidate millions of snapshots for guests who may never come back.
- With LLM rerank enabled, one full rebuild costs 3M guests × 4 slots × $0.00031 ≈ **$3,700 for a single catalog event**, even with gpt-5-nano.

### 5.2 Cache memory
| Strategy | Size per guest | 3M guests | Approximate managed cost |
|---|---|---|---|
| Eager, 4 slots × 20 items with explanations (~2 KB per slot) | ~8 KB | **~24 GB RAM** | Hundreds of $ per month, and a cluster to run |
| Eager, product IDs and scores only | ~1.5 KB | ~5 GB RAM | Lower, but still mostly wasted |
| **Session-scoped (adopted)**: only guests with a live session; at peak ~60k concurrent × 4 slots × 2 KB | — | **~0.5 GB** | Fits in Postgres (UNLOGGED table); no separate cache server needed |

### 5.3 Stale data
Precomputed lists go stale anyway, which is why the API already re-checks stock and price on every request.

---

## 6. Adopted design: lazy, session-scoped recommendations

Recorded as [ADR-0011](adr/0011-lazy-session-recommendations.md), which supersedes ADR-0009.

1. **Keep the profile, not the list.** When memory changes, update only the guest's **profile**: a profile embedding plus a compact summary of filters such as sizes, exclusions and budget. Store it in Postgres as `guest_profile`, using `halfvec` and 512 dimensions, about 1 KB per guest (≈ 3 GB on disk for 3M guests). This costs about $0.000006 per update.
2. **Compute on demand, warm at session start.**
   - The first event of a session (from the head or Cloud SDK) triggers an asynchronous *warm-up*.
   - The warm-up runs vector search with the profile embedding, then filters and scoring: about 20–60 ms, with no LLM.
   - It caches the result in the session cache (HybridCache: in-memory L1, Postgres UNLOGGED L2 by default, Valkey optional; see [ADR-0006](adr/0006-hybrid-cache-valkey-optional.md)) with a **sliding TTL** of 30 minutes to 24 hours.
   - By the time the first recommendation slot is requested, the list is usually already cached.
   - On a cold miss it is computed inline, which still fits the latency budget because there is no LLM.
3. **No fan-out on catalog changes.** `CatalogChanged` updates product embeddings only; live filters and the TTL take care of freshness. Cached lists for active sessions are dropped only when they contain an affected product.
4. **Template-based explanations by default.** "Because you prefer Nike running shoes" is generated from the fact that matched, at **$0 LLM cost**. LLM rerank is an **opt-in per slot** (e.g. `pdp` only), runs only for live sessions, and is cached by the hash of profile plus candidates.
5. **Precompute only for campaigns.** Recommendations for email or other offline channels are computed in batch, only for the target segment, at send time.
6. **Optional on-return extraction (`Extraction:Mode = OnReturn`, off by default).**
   - Raw text from anonymous, non-purchasing visitors is stored. Facts are extracted only when the visitor **returns, identifies themselves or buys**.
   - Behaviour aggregates still apply right away, so the first page of a returning visit stays personalized.
   - Since most anonymous visitors never return, this can cut extraction batches by an estimated 40–70 %. That figure needs to be checked against your traffic data.

### Effect at 3M monthly active guests
| | First draft (eager) | Adopted (lazy) |
|---|---|---|
| Cache memory | ~24 GB of Valkey RAM | ~0.5 GB, held in Postgres by default, so Valkey isn't needed |
| Rerank LLM | ~$3,700 per catalog event, plus rebuilds on every memory change | $0 by default; with `pdp` rerank on 6M sessions/month and gpt-5-nano ≈ $1,900/month, and less after caching |
| Extraction LLM (gpt-5-nano; gpt-5-mini since T2.6, see §4) | ~$280 / month | ~$280, or **~$85–170** with lazy extraction (gpt-5-mini: ~$430–1,230, or ~$130–740 with lazy extraction) |
| Recommendations p95 | < 100 ms (cache) | < 100 ms when warm; ~60–100 ms on a cold miss |

---

## 7. Cost controls built into the design
- **Playground calls are tagged:** LLM calls from the admin playgrounds use the role tag `Playground`. They count against the tenant's daily budget and appear separately in cost telemetry, so testing never hides inside production numbers.
- **Per-guest batching:** extraction runs once per closed session, not once per message.
- **Prompt caching:** a stable system prompt and schema prefix, so about half of the input is billed at the cached rate.
- **Minimal reasoning effort** and short structured output, with a hard `max_output_tokens`.
- **Pre-filter:** a heuristic or nano classifier skips text with nothing worth remembering (e.g. "ok", "thanks", order-status questions).
- **Batch API** for backfill, reviews and re-processing, at 50 % off.
- **Budget guard:** a daily token limit per tenant. When it's exceeded, extraction pauses and queues work instead of failing; recommendations carry on without LLM.
- **Cost telemetry:** OpenTelemetry metrics for tokens and $ by role, model and tenant, with alerts.

---

## 8. Recommendation
- **Extraction:** start with **gpt-5-nano**, and fall back to **gpt-5-mini** only if nano misses the golden-set quality bar (P2 exit criterion). Run Haiku 5.5 and Gemini Flash-Lite through the same golden set; changing models is a configuration change. **2026-11-06 (T2.6):** nano missed the recall bar (0.59–0.68), so `Extraction` runs gpt-5-mini with prompt `extraction.v2`.
- **Embeddings:** text-embedding-3-small at 512 dimensions.
- **Recommendations:** **lazy, session-scoped** (adopted), with template explanations and per-slot opt-in LLM rerank.
- **Cache:** Postgres as L2 by default; switch to Valkey only when the thresholds in [solution-architecture.md §10](architecture/solution-architecture.md#when-to-turn-on-valkey) are reached.
- **On-return extraction:** available as a setting; decide whether to turn it on after measuring your share of returning visitors.

## Sources (pricing)
- [OpenAI API pricing per 1M tokens (2026), silicondata.com](https://www.silicondata.com/use-cases/openai-api-pricing-per-1m-tokens)
- [OpenAI API pricing (November 2026), benchlm.ai](https://benchlm.ai/openai/api-pricing)
- [OpenAI Embeddings pricing, costgoat.com](https://costgoat.com/pricing/openai-embeddings)
- [LLM API pricing comparison 2026, spheron.network](https://www.spheron.network/blog/llm-api-pricing-comparison-gpt-claude-gemini-deepseek-2026/)
- [LLM pricing 2026, benchlm.ai](https://benchlm.ai/blog/posts/llm-pricing-2026)
