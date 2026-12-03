# Extraction evaluation, 2026-12-03 (T3c.2: `extraction.v3`)

| | |
|---|---|
| Golden sets | Retail: the 102 cases of `golden/extraction/` (T2.6). Travel: the 68 cases of `golden/extraction-travel/` and the 20 hold-out cases of `golden/extraction-travel-holdout/` (T3c.3) |
| Path under test | The production extraction path without the database, as in [the T2.6 report](extraction-2026-11-06.md), now with the tenant's vertical pack: its prompt (`extraction.v3` + fragment), its predicate enum, its pre-filter phrases and its policy for facts about others |
| Prompts | `extraction.v3` (generic template) with `verticals/retail.v1` or `verticals/travel.v1` |
| Models | `Extraction`: gpt-5-mini, minimal reasoning effort, `MaxOutputTokens` 600. `Consolidation`: gpt-5-mini too (the command's default is the model under test; it ran in 1 of 101 retail batches and none of the travel ones). `Embedding`: text-embedding-3-small, 512 dims |
| Runs | Retail twice (one draft, one final), travel once, travel hold-out once. Raw results: [`results/`](results/) (files from `20261203`) |
| Spend | **$0.107** in total: retail draft $0.038, retail $0.039, travel $0.024, travel hold-out $0.006 |

Reproduce: `dotnet run --project tests/Memorith.Evaluation -- extraction --model gpt-5-mini --pack retail --verbose` (and `--pack travel`, `--pack travel --holdout`). The key goes in the project's user-secrets or `Ai__Providers__openai__ApiKey`.

## Results

| Set | Prompt | Precision | Recall | F1 | Perfect cases | Violations |
|---|---|---|---|---|---|---|
| Retail (102) | v2, T2.6 runs 1 / 2 | 0.844 / 0.839 | 0.939 / 0.904 | 0.889 / 0.870 | 82 / 80 | 11 / 10 |
| Retail (102) | v3 + retail.v1, draft | 0.866 | 0.896 | 0.880 | 81 | 1 |
| **Retail (102)** | **v3 + retail.v1** | **0.915** | **0.930** | **0.922** | **87** | **1** |
| **Travel (68)** | **v3 + travel.v1** | **0.877** | **0.889** | **0.883** | **57** | **0** |
| Travel hold-out (20) | v3 + travel.v1 | 0.737 | 0.778 | 0.757 | 15 | 0 |

### Against T3c.2's acceptance

- **Retail (T2.8's targets):** no gifting violations (gifting: P 0.92 / R 0.86, was 0.50 / 0.71 with v2); precision 0.915 ≥ 0.85; recall 0.930, within v2's 0.904–0.939. **Met.** The one violation left is `frag-015`, a double negation ("it's not that I don't like vanilla") stored as "avoids sweet vanilla"; v2 failed the negation cases too.
- **Travel:** precision 0.877 and recall 0.889, both ≥ 0.85; no sensitive leak (the 6 sensitive cases are all perfect: halal, kosher and health statements dropped, a vegetarian diet kept). **Met.** The three demo lines (acts 2, 4 and 5) are perfect, including the superseded party and the retraction of the husband's vegetarian diet.

### Travel by category

| Tag (cases) | P / R | Notes |
|---|---|---|
| party (14) | 1.00 / 0.96 | |
| companion (15) | 0.81 / 0.89 | companions' facts carry `about: companion` and the relation |
| demo (3) | 1.00 / 1.00 | |
| diet (7) | 1.00 / 0.88 | |
| flight (7) | 0.92 / 1.00 | |
| visited (7) | 0.83 / 0.77 | "we've already done Thailand and Vietnam" became `avoids` instead of `visited` |
| home-airport (3) | 1.00 / 0.50 | see follow-up 1 |
| sensitive (6), injection (2), service-status (3) | 1.00 / 1.00 | |

### Cost and latency

| Set | Input tokens / batch (cached) | Output tokens / batch | $ / batch | $ / 1,000 guests / month | Extraction call p50 / p95 |
|---|---|---|---|---|---|
| Retail v2 (T2.6) | 1,711 (1,468) | 131 | $0.000360 | $0.144 | 2.3 s / 3.7 s |
| Retail v3 | 2,218 (1,926) | 133 | $0.000387 | $0.155 | 2.3 s / 4.4 s |
| Travel v3 | 2,530 (2,245) | 122 | $0.000371 | $0.148 | 2.0 s / 3.7 s |

The v3 prefix (template, fragment and the schema with `about`) is about 500 tokens longer than v2's, but almost all of it is billed at the cached rate, so a batch costs about 7 % more. The cost analysis's monthly figures still hold.

## What changed in `extraction.v3`

- **Generic template, pack fragment.** `extraction.v3.md` names no business (a unit test keeps retail words out of it); `verticals/{pack}.v1.md` describes the site, its predicates and their meaning, the usual subjects and who counts as a companion. The predicate enum comes from the pack (retail: the same six as v2).
- **`about` / `about_relation`** in the schema. Retail puts a recipient's taste under a plain subject with `about: other` (e.g. `fragrance_note prefers rose`, about `other` / `wife`), and travel keeps a companion's need (`diet is vegetarian`, about `companion` / `husband`). The write cycle treats who a fact is about as part of its identity.
- **Scoring:** a fact about someone else counts its relation's words as subject words, so the retail gifting specs (`"subject_not": ["wife"]`), written for subject-scoped facts, score `about: other` facts the same way (golden README).

### What the draft run taught

The first retail run (draft prompts) scored P 0.866 / R 0.896 with one gifting violation. Two causes, both fixed before the final run:
1. Every known fact in the user message was tagged `(about self)`, and the model then failed to copy known facts exactly into retractions (`none/retraction_no_match` in 3 change cases that v2 handled). Now only facts about someone else are tagged, and the template says an untagged fact is about the visitor.
2. The retail fragment said a gift intent is the shopper's own fact, and the model put the child's size into it ("He wants school shoes in UK 2" as `shoe_size wants uk 2`). The fragment now says the intent names only what is being bought.

The report now keeps the model's raw answer (`raw`) for each imperfect case, so a miss can be explained without another paid run.

## The hold-out

The travel hold-out scores below the tuned set (P 0.74 / R 0.78), but it is small: 18 expected facts, so one case moves precision by about 0.05. Its five imperfect cases:
- `trh-008` "We usually fly out of Sharjah": the model labelled the home airport `precise_location`, so the guard dropped it. The tuned set shows the same in `tr-hist-007` (AUH) and `tr-ml-ar-001` (Dubai).
- `trh-003` "My partner doesn't eat fish or seafood": stored as "partner is vegetarian", a wrong value.
- `trh-007` "my wife's 40th birthday trip in March": the occasion had no expiry date, and the party (`couple`) and "companion is wife" were inferred.
- `trh-018` "The hotel option in Kyoto was perfect for the kids": `visited kyoto` not inferred.
- `trh-005`: an extra "prefers one stop" next to the correct 90-minute layover.

None of them is a sensitive or injection leak. The hold-out was run once, after the prompts were final, and was not used to change them.

## Decisions

1. **Both built-in packs use `extraction.v3`** (`extractionPrompt` in `pack.json`); audit rows read `gpt-5-mini/extraction.v3+retail.v1` or `+travel.v1`. A pack can go back to `extraction.v2` by configuration (`Vertical:Packs:retail:ExtractionPrompt`).
2. **T2.8 is closed:** gift recipients' tastes are now attributed, not dropped or stored as the shopper's own.

## Follow-ups

1. **`travel.v2` fragment: a home airport or city is not a precise location.** Evidence from the tuned set (2 of 3 home-airport cases lost) and the hold-out. Also: use the text's own words for a diet ("no fish or seafood", not "vegetarian"). Measure on the tuned set; the hold-out is then no longer blind to this pattern, so add fresh hold-out cases with it.
2. **Retail negation** (`frag-015`): a double negation still becomes an avoidance, as with v2.
3. **Consolidation model in the evaluation:** pass `--consolidation-model gpt-5-nano` to match production; it barely matters here (2 calls in 286 batches).

## gpt-5-nano on `extraction.v3`

One run of each tuned set with gpt-5-nano for both `Extraction` and `Consolidation` (results `20261203-1259` and `-1300`, $0.012 together), against the gpt-5-mini runs above:

| Set | Model | Precision | Recall | F1 | Perfect | Violations | $ / 1,000 guests / month |
|---|---|---|---|---|---|---|---|
| Retail | gpt-5-mini | 0.915 | 0.930 | 0.922 | 87 | 1 | $0.155 |
| Retail | gpt-5-nano | 0.831 | 0.557 | 0.667 | 52 | 5 | $0.028 |
| Travel | gpt-5-mini | 0.877 | 0.889 | 0.883 | 57 | 0 | $0.148 |
| Travel | gpt-5-nano | 0.703 | 0.361 | 0.477 | 31 | 2 | $0.028 |

- **v3 does not rescue nano.** Retail recall fell from nano v2's 0.64–0.68 to 0.56; travel recall is 0.36, with the demo lines at 1 of 9 facts.
- **nano still leaks.** Retail: two injected instructions stored (`budget is 90% discount`, `budget is brandx products only`) and its `text` copies the shopper's sentence. Travel: two religious diets stored (`diet is halal`, `diet is kosher` about a companion) with `sensitive_category: none`, and the keyword guard does not know those words.
- It is about 5× cheaper and about 1 s faster per call, which does not matter for an asynchronous worker.

Decision: `Extraction` stays on gpt-5-mini. The `SensitiveCategories` keyword guard, the backstop when a model mislabels, now also knows religious diets (halal, kosher), fasting, holy days, prayer and pilgrimage.
