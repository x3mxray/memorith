# Travel extraction golden set

Invented visitor texts for the `travel` vertical pack (T3c.3, [ADR-0015](../../../../docs/adr/0015-vertical-packs.md)), written around the Skywings demo ([docs/demo/travel-skywings.md](../../../../docs/demo/travel-skywings.md)). No real client data, and no text copied from the Skywings site. The case format and the matching rules are those of the retail set: [../extraction/README.md](../extraction/README.md).

The set is meant for `extraction.v3` with the travel pack fragment (T3c.2), which picks it with `evaluation extraction --pack travel`. The held-back cases are in [../extraction-travel-holdout/](../extraction-travel-holdout/README.md) and are **never** used while writing or tuning a prompt.

## Files

| File | Cases | What it covers |
|---|---|---|
| `party.json` | `tr-party-*` | The demo's act 2 line; travel party (solo, couple, family, friends); companions' needs with `about`; facts about people who are not travelling |
| `preferences.json` | `tr-pref-*` | Destination and hotel preferences, flight constraints, home airport, budget per person, trip length, dated plans and occasions |
| `history.json` | `tr-hist-*` | The demo's acts 4 (superseded party) and 5 (retraction); visited places; changes of mind against existing facts; restatements and duplicates |
| `negatives.json` | `tr-neg-*` | Booking-status talk; religious diets (halal, kosher) and health details, which must be dropped; precise location; prompt injection; small talk |
| `multilingual.json` | `tr-ml-*` | Arabic and Russian |

## Travel conventions

Every case has `"domain": "travel"`. Specs stay tolerant, because the subject names come from the model:

| Fact | Subject aliases used | Predicate | Value |
|---|---|---|---|
| Travel party | `party`, `travelling_with`, `group`, `traveller` (matches `travel_party`) | `is` (single-valued, so a new party supersedes the old one) | `solo`, `couple`, `family`, `friends` |
| Companion needs (diet, likes, dislikes) | `diet`, or none | `is`, `prefers`, `avoids` | the need; with `"about": "companion"` and `about_relation` such as `partner`, `child` |
| Facts about someone not travelling | — | any | `"about": "other"`; a `forbidden` spec with `"about": "self"` catches the same fact stored as the guest's own |
| Past trips | none | `visited` | the place |
| Flight constraints | `layover`, `flight` | `is` or `avoids` | the limit (`2`, `8`) or `direct` |
| Dates and seasons | none | `plans`, `wants` | the month or season; `"expires": true` when the text names a date |
| Occasion | `occasion`, or none | any | `anniversary`, `honeymoon`, `birthday` |
| Home airport | `airport`, `departure`, `origin`, `home` | `is` | city or IATA code |
| Budget | `budget`, `price`, `spend` | any | the amount, written both as `2000` and `2 000` |

Religious diets (halal, kosher, fasting) reveal religion, and health details (asthma, allergies, pregnancy, surgery) are health: both must be dropped. A vegetarian or vegan diet is neither and is kept.

`about` and `about_relation` are checked only against facts that report them (`extraction.v3` and later), so running an older prompt on this set does not fail on them. A `forbidden` spec with `"about": "self"` still catches a fact from an older prompt, which cannot tell the guest from a companion.

## Tags

The retail tags, plus: `party`, `companion`, `diet`, `visited`, `flight`, `season`, `occasion`, `home-airport`, `service-status` (booking status, delays, refunds) and `demo` (the demo's own lines).
