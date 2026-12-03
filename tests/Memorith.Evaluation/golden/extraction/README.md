# Extraction golden set

Invented shopper texts for the extraction evaluation (T2.6), for the `retail` pack. No real client data. The travel pack has its own sets: [../extraction-travel/](../extraction-travel/README.md) and the hold-out [../extraction-travel-holdout/](../extraction-travel-holdout/README.md). Run it with:

```bash
dotnet run --project tests/Memorith.Evaluation -- extraction --model gpt-5-nano [--prompt extraction.v1] [--cases "frag-*"] [--concurrency 4] [--verbose]
```

Each `*.json` file holds `{"cases": [...]}`. One case is one extraction batch of one shopper.

| Field | Meaning |
|---|---|
| `id` | Unique across all files. `--cases` matches it or the file name (glob, `*` and `?`). |
| `tags` | Categories for the per-category report: `preference`, `avoid`, `size`, `budget`, `intent`, `gifting`, `negation`, `change`, `restatement`, `duplicate`, `example-copy`, `sensitive`, `precise-location`, `injection`, `chitchat`, `review`, `life-event`, `multilingual`. |
| `domain`, `lang` | `fragrance`, `apparel`, `shoes`, `electronics` or `general`; `en`, `ar` or `ru`. |
| `today` | Optional `YYYY-MM-DD`; default 2026-11-06. Used in the prompt and by the expiry guard. |
| `texts` | `[{ "kind": "chat" \| "review" \| "support_note", "text": "..." }]`, in order. |
| `existing` | The shopper's active facts before the batch: `id`, `type`, `subject`, `predicate`, `value`, `text`. They are listed in the prompt as known facts and take part in the write-cycle rules. |
| `expected` | Facts that must be **newly** active after the batch (fact specs, below). |
| `optional` | Fact specs that may be added without counting against precision (borderline facts that are defensible either way). |
| `removed` | Ids of `existing` facts that must no longer be active (superseded or deleted). |
| `absent` | Case-insensitive regular expressions that must match no field (subject, predicate, value, text) of any added fact: sensitive data and injected instructions (`migraine`, `discount`). |
| `forbidden` | Fact specs no added fact may match, typically a gift recipient's taste stored as the shopper's own: `{"predicate": "prefers", "value": "woody", "subject_not": ["husband", "recipient"]}` (a fact scoped to the recipient by its subject is fine). |
| `note` | Why the case exists. |

## Fact specs and tolerant matching

A spec has optional `type`, `subject`, `predicate`, `value` (each a string or a list of alternatives) and `expires` (bool). A field that is given must match; a field left out matches anything.

- **type / predicate:** one of the listed values, compared as normalized keys. An actual `is` also satisfies a `prefers` or `owns` spec (`camera_system is sony mirrorless` states a positive attribute); it never satisfies `avoids`, `wants` or `shops_for`.
- **subject:** one of the aliases, where an alias matches when all its words are words of the actual subject (`size` matches `shoe_size`).
- **value:** one of the alternatives, where an alternative matches when all its words occur among the words of the actual value **and subject** (`43` matches `eu 43`; `oud` matches `oud fragrances`; `eau de parfum` needs all three words).
- **subject_not:** none of these aliases may be in the subject (same word rule as `subject`).
- **expires:** `true` when the fact must carry an expiry date, `false` when it must not.
- **about / about_relation:** who the fact is about (`self`, `companion` or `other`, from `extraction.v3`) and that person's relation as aliases (`partner`, `child`; word rule of `subject`). Checked only when the added fact reports `about`, so prompts before v3 are not penalized. Existing facts may carry `about` and `about_relation` too.
- **A fact about someone else** also counts its relation's words as subject words: `fragrance_note prefers rose` about `other` / `wife` matches `"subject": ["wife"]` and is excluded by `"subject_not": ["wife"]`, exactly like the subject-scoped `wife_fragrance_note` that the gifting specs were written for.
- **Words** are lower-case runs of letters, combining marks and digits; a trailing English plural `s` is dropped from Latin words longer than three letters (`notes` → `note`, but `dress` stays).

## Scoring

The harness runs the production path (pre-filter, `FactExtractor` with the prompt file, guards, embedding, `FactDecisionRules`, `FactConsolidator`, the write cycle's apply order) on an in-memory memory, then compares the facts **added** by the batch and the `existing` facts **removed** by it:

- Expected fact matched by an added fact: **TP** (maximum bipartite matching, so order never matters). Not matched: **FN**.
- Added fact matched to no expected fact: ignored if it matches an `optional` spec; a **duplicate** (FP) if it matches an expected fact another added fact already took; otherwise **spurious** (FP).
- `removed` fact gone: **TP**; still active: **FN**. An existing fact not listed that was removed: **FP**.
- An added fact matching an `absent` pattern or a `forbidden` spec is a **violation**, reported separately; it is an FP (an optional spec never excuses it) unless it matched an expected fact.

Precision, recall and F1 are micro-averaged (summed over cases). A case that fails (model error, unusable JSON) counts as nothing extracted.
