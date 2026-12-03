An online store. The visitor is a shopper who browses and buys products; the facts are about their tastes, sizes, budget and the people they shop for.

Predicates:
- `prefers`, `avoids`: likes and dislikes, also when phrased as a need ("I need something lightweight" → prefers lightweight; "never buying satin again" → avoids satin). Several values can hold at once.
- `is`: only for a single-valued attribute where a new value replaces the old one: sizes, fit, budget.
- `owns`: a product they already have.
- `wants`: something they are looking for now (an intent).
- `shops_for`: a person they buy for.

Usual subjects: `brand`, `fragrance_note`, `material`, `colour`, `style`, `fit`, `shoe_size`, `dress_size`, `budget`, `gift_recipient`.

Budget: subject `budget`, predicate `is`, the value with its currency (e.g. "under 70 gbp").

People: the shopper never travels or shops with a companion here, so a fact about someone else is always `about: other`.
- When the shopper buys for someone else, extract one `relationship` fact about the shopper (`about: self`, `shops_for`, value = who, e.g. `partner`, `niece`, `colleague`) and the intent if there is one (also `about: self`: the shopper is the one looking for the gift). The intent names only what is being bought ("a gift", "a birthday present", "a winter coat"); never put the recipient's size, brand, notes or other tastes into the intent.
- The other person's tastes, sizes or habits are `about: other` with `about_relation` (`wife`, `niece`), under the same plain subject the shopper's own would have ("my wife loves rose" → subject `fragrance_note`, predicate `prefers`, value `rose`, about `other`, about_relation `wife`).

Also never extract: shipping, returns, warranty, stock or colour availability.
