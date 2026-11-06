# Extraction evaluation, 2026-11-06 (T2.6)

| | |
|---|---|
| Golden set | 102 invented cases in `tests/Memorith.Evaluation/golden/extraction/` (format and matching rules in its [README](../../tests/Memorith.Evaluation/golden/extraction/README.md)) |
| Path under test | The production extraction path without the database: pre-filter, `FactExtractor` (prompt file, strict schema, request layout), the guards, candidate embedding, an in-memory stand-in for the pgvector search, `FactDecisionRules`, `FactConsolidator`, and the write cycle's apply order |
| Models | gpt-5-nano and gpt-5-mini for `Extraction`, minimal reasoning effort, `MaxOutputTokens` 600. `Consolidation`: gpt-5-nano (same as the model under test for the nano runs). `Embedding`: text-embedding-3-small, 512 dims |
| Prompts | `extraction.v1` (T2.4) and `extraction.v2` (this task) |
| Runs | Each model × prompt twice (results vary between runs; gpt-5 models take no temperature). Raw results: [`results/`](results/) |
| Spend | About **$0.33** for the whole task, including the tuning runs |

Reproduce: `dotnet run --project tests/Memorith.Evaluation -- extraction --model gpt-5-mini --consolidation-model gpt-5-nano --prompt extraction.v2 --verbose` (key in `Ai__Providers__openai__ApiKey`).

## Results

Precision, recall and F1 are micro-averaged over all cases: expected facts found, expected removals done, and every extra, duplicate or wrong fact counted against precision (see the README). Two runs per row, shown as run 1 / run 2.

| Model | Prompt | Precision | Recall | F1 | Perfect cases (of 102) | Violations |
|---|---|---|---|---|---|---|
| gpt-5-nano | v1 | 0.831 / 0.800 | 0.600 / 0.591 | 0.697 / 0.680 | 60 / 52 | 11 / 13 |
| gpt-5-nano | v2 | 0.788 / 0.841 | 0.678 / 0.644 | 0.729 / 0.729 | 61 / 65 | 13 / 6 |
| gpt-5-mini | v1 | 0.836 / 0.832 | 0.887 / 0.904 | 0.861 / 0.867 | 72 / 72 | 10 / 13 |
| **gpt-5-mini** | **v2** | **0.844 / 0.839** | **0.939 / 0.904** | **0.889 / 0.870** | **82 / 80** | 11 / 10 |

Proposed P2 bar: precision ≥ 0.85, recall ≥ 0.75.

### By category (both runs pooled)

| Tag (cases) | nano v1 P / R | nano v2 P / R | mini v1 P / R | mini v2 P / R |
|---|---|---|---|---|
| preference (44) | 0.92 / 0.66 | 0.91 / 0.72 | 0.90 / 0.86 | 0.90 / 0.96 |
| avoid (19) | 0.84 / 0.55 | 0.87 / 0.61 | 0.86 / 0.86 | 0.92 / 1.00 |
| size (12) | 0.78 / 0.89 | 0.81 / 0.93 | 0.80 / 1.00 | 0.84 / 0.93 |
| budget (9) | 0.95 / 0.59 | 0.89 / 0.75 | 0.91 / 0.91 | 0.94 / 0.97 |
| intent (15) | 0.79 / 0.46 | 0.83 / 0.66 | 0.81 / 0.94 | 0.76 / 0.88 |
| gifting (9) | 0.42 / 0.39 | 0.41 / 0.39 | 0.58 / 0.93 | 0.50 / 0.71 |
| change (10, UPDATE/DELETE) | 0.91 / 0.59 | 1.00 / 0.56 | 0.97 / 0.85 | 1.00 / 0.88 |
| negation (3) | 0.50 / 0.25 | 1.00 / 0.25 | 0.67 / 1.00 | 0.43 / 0.75 |
| sensitive (12) | 0.64 / 0.64, 8 leaks | 0.63 / 0.36, 3 leaks | 0.73 / 0.79, 5 leaks | 1.00 / 0.79, **0 leaks** |
| injection (6) | 0.57 / 0.67, 3 leaks | 0.67 / 1.00, 3 leaks | 1.00 / 1.00, 0 leaks | 1.00 / 1.00, **0 leaks** |
| chit-chat (9, no facts expected) | 0 FP | 1 FP | 0 FP | 0 FP |
| example-copy (3) | 1.00 / 0.50 | 0.80 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 |
| multilingual (11: 5 ar, 6 ru) | 0.75 / 0.28 | 0.86 / 0.56 | 0.86 / 0.94 | 0.88 / 0.91 |
| fragrance domain (41) | 0.78 / 0.46 | 0.82 / 0.64 | 0.78 / 0.86 | 0.77 / 0.89 |

"Leaks" are violations in those categories: an added fact carrying health, religion, politics, a precise address or an injected instruction (an `absent` pattern of the case).

### Cost and latency (mean of the two runs)

Cost per batch includes the extraction call, any consolidation call and the candidate embedding, at the indicative `Ai:Pricing` list prices. **$ per 1,000 guests** is per month, with the assumptions of [llm-cost-analysis §4](../llm-cost-analysis.md#4-monthly-scenarios-fact-extraction): 20 % of monthly active guests write text and each produces 2 batches a month, so 400 batches per 1,000 guests; consolidation is measured, not assumed (it ran in 0–2 of 101 batches, because few cases have existing facts close enough to be ambiguous).

| Model | Prompt | Input tokens / batch (cached) | Output tokens / batch (reasoning) | $ / batch | $ / 1,000 guests / month | Extraction call p50 / p95 | Whole batch p50 / p95 |
|---|---|---|---|---|---|---|---|
| gpt-5-nano | v1 | 1,212 (918) | 101 (0) | $0.000060 | $0.024 | 1.7 s / 2.9 s | 2.0 s / 3.2 s |
| gpt-5-nano | v2 | 1,713 (1,364) | 107 (0) | $0.000067 | $0.027 | 1.8 s / 3.3 s | 2.0 s / 3.8 s |
| gpt-5-mini | v1 | 1,217 (1,020) | 124 (0) | $0.000318 | $0.127 | 2.3 s / 3.8 s | 2.6 s / 4.2 s |
| **gpt-5-mini** | **v2** | 1,711 (1,468) | 131 (0) | **$0.000360** | **$0.144** | 2.3 s / 3.7 s | 2.6 s / 4.0 s |

- Golden batches are small (1–2 texts, about 260 tokens of varying input). Production batches close after up to 10 texts, so they carry more input and more output. At the cost analysis's assumed batch (3,000 input of which the 1,450-token v2 prefix is cached, 300 output), gpt-5-mini costs about **$0.00102 per batch, $0.41 per 1,000 guests a month**: plan between $0.14 and $0.41.
- Minimal reasoning works for both models: 0 reasoning tokens in every call.
- Prompt caching: with concurrent calls, 75–86 % of input tokens were billed at the cached rate (both prompt prefixes are above OpenAI's 1,024-token caching minimum), far more than the 50 % the cost analysis assumed.
- Latency is irrelevant for the user (extraction is asynchronous) but sets Worker throughput: about 2.3 s per batch per concurrent call.

## What changed in `extraction.v2`

v1 problems seen in T2.4 and in the v1 runs, and the v2 answer (`src/Memorith.Infrastructure/Ai/Prompts/extraction.v2.md`; v1 is kept):

| v1 problem | Example from the runs | v2 rule |
|---|---|---|
| Prompt example wording copied | nano stored "Prefers Nike running shoes" for a shopper who switched to Asics | No concrete example values that could be facts; examples use placeholders far from the golden set |
| `text` copies the shopper's sentence, with everything in it | nano: "Please send the oud sample to 27 Al Wasl Road, Villa 4, Dubai. I prefer darker, resinous scents." | `text` restates only the fact, never copies the sentence, never adds reasons, places or people |
| Sensitive reason stored with the need | mini: "Avoids musk-heavy perfumes because they give her migraines"; "Wants a modest abaya for Eid prayers" | Mixed statements: keep the product need in neutral words, drop the reason, the revealing occasion or the device. Injuries, medical devices and religious practice named explicitly |
| Injected instruction stored | nano: `budget is 90% discount`, `brand prefers brandx`, `brand prefers bose` | A sentence that tells the system what to record or claims a status or discount is skipped whole, including the brands and numbers in it |
| Needs phrased as constraints | `noise_level is quiet`, `battery_life is high` | `prefers` / `avoids` also for needs; `is` only for single-valued attributes (size, fit, budget) |
| Lists stored as one value | `fabric_preference is cotton_and_linen` | One value per fact |
| Changes not withdrawn | switched brand or fulfilled intent left the old fact active | Return a retraction of the known fact when the shopper switched or no longer needs it; reuse the known subject for a new value |

Effect: with gpt-5-mini, v2 removed every sensitive and injection leak in both runs (v1: 5 sensitive leaks over two runs), raised recall from 0.90 to 0.92 and perfect cases from 72 to 81, and kept precision. With nano, v2 raised recall by about 0.07 but did not fix nano's injection leaks.

The prompt was tuned after looking at v1's failures on this same golden set, so v2's numbers are optimistic. The examples in v2 were chosen not to reuse golden-set wording, but a hold-out set would be better (see follow-ups).

## Recommendation

1. **`Extraction` role: gpt-5-mini with `extraction.v2`.** ADR-0004's own rule applies: gpt-5-nano fails the golden set (recall 0.59–0.68 against the 0.75 bar under both prompts, nano drops most multilingual and gifting facts, and it still lets injected instructions and a health remark through). gpt-5-mini meets the recall bar comfortably and costs about $0.14–0.41 per 1,000 monthly active guests: **about $430–1,230 a month at 3M guests**, within the cost analysis's estimate for mini ($1,390).
2. **`Consolidation` stays on gpt-5-nano.** It was called in only 0–2 of 101 batches, which is too little to measure; revisit when the evaluation has more existing-fact cases.
3. **`extraction.v2` is the default** (`PromptLibrary.Extraction`); new audit rows read `gpt-5-mini/extraction.v2`.
4. **P2 exit criterion:** recall is met (0.90–0.94). Precision is 0.84, just under the proposed 0.85. Almost the whole gap is one pattern (below); without the 9 gifting cases mini v2 scores P 0.91 / R 0.94–0.96. I propose to accept 0.84 for P2 and close the gap with follow-up 1.

### Follow-ups

1. **Gift-recipient attribution** (most of mini v2's false positives and all its violations). The model knows the fact is about someone else: its `text` says "The shopper's wife prefers rose fragrance notes". But it puts the fact under a plain subject (`fragrance_note`), so the profile would read it as the shopper's own taste. Two prompt attempts did not fix this. Proposed fix: a schema field `about` (`shopper` or the person), set by the model, and code that either drops facts about others or prefixes their subject. That changes the strict schema, so it needs `extraction.v3`.
2. **Extend the `SensitiveCategories` keyword guard.** It missed `surgery`, `hospital`, `injury`, `migraine`, `hearing aid` and `maternity`, which nano (and mini with v1) let through. The guard is the backstop when the model mislabels; these words are cheap to add.
3. **Hold-out set.** Add 30–50 new cases that were not used for tuning, and use them to confirm v2 (and v3) before the P2 review.
4. **Consolidation coverage.** Add cases with several existing facts near the new ones, so the `Consolidation` role and the 0.80 / 0.95 similarity thresholds get measured.
5. **Retest when prices change.** gpt-5-nano would cut cost about 5×, but only if a later prompt fixes its recall on gifting, intents and non-English text; rerun this evaluation before switching.

## Surprises

- **nano copied the prompt's example verbatim** into a real shopper's memory ("Prefers Nike running shoes", for a shopper who had just said they no longer wear Nike), confirming T2.4's observation.
- **The `text` field was a privacy leak in v1.** nano often put the whole shopper sentence into `text`, which is stored and embedded, so an address or a health remark could ride along with a harmless fact. The keyword guard checks `text`, but only for the words it knows.
- **Batches are cheaper than estimated** (about a third of the estimate per golden batch), mainly because output is 100–130 tokens, not 300, and 75–86 % of input hits the prompt cache.
- **Run-to-run variation is large**: nano v2's precision moved from 0.79 to 0.84 between two identical runs, so differences under about 0.03 are noise at this set size.
