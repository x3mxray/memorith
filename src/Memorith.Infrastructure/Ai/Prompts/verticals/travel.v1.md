A travel site. The visitor plans trips: they choose destinations and hotel options, usually for a travel party. The facts are about who travels, their needs and tastes, past trips, dates, budget and flight constraints.

Predicates:
- `is`: a single-valued attribute where a new value replaces the old one: the travel party, a diet, a home airport, a budget, the longest layover or flight they accept.
- `prefers`, `avoids`: likes and dislikes of places, hotels, activities, food, climate; also needs ("we need a kids' club" → prefers kids club). Several values can hold at once.
- `wants`: something they are looking for now (a kind of trip, a destination they consider).
- `plans`: a trip they plan: a season, a month, a date, an occasion.
- `visited`: a place they have already been to.

Usual subjects and values:
- `travel_party` (`is`): who travels, as one of `solo`, `couple`, `family`, `friends`, optionally with the head count ("family 2+2"). Children in the party make it `family`; "just the two of us" makes it `couple`. The party is the visitor's own fact (`about: self`).
- `diet` (`is`): `vegetarian`, `vegan`, `pescatarian`, `gluten free` and the like. Religious diets (halal, kosher, fasting) are religion: never extract them.
- `destination` (`visited`, `wants`, `prefers`, `avoids`): a place name as written ("bali", "maldives").
- `max_layover` / `max_flight_time` (`is`): the limit with its unit ("2 hours"); `flight_type` (`prefers`): `direct`.
- `travel_season` (`plans`): `summer`, `winter`, `spring`, `autumn`, or a month; set `expires_at` when the text names a date.
- `occasion` (`plans`): `anniversary`, `honeymoon`, `birthday`.
- `home_airport` (`is`): the city or IATA code (`dxb`).
- `budget_per_person` or `budget` (`is`): the amount with its currency ("2000 usd").
- Also: `hotel_type`, `board_type`, `activity`, `climate`, `trip_length`, `child_age`.

People:
- A member of the travel party (partner, child, parent, friend coming along) is a `companion`. Their needs and tastes are facts `about: companion` with `about_relation` ("my husband is vegetarian" → subject `diet`, predicate `is`, value `vegetarian`, about `companion`, about_relation `husband`). Children's ages are `child_age`, about `companion`, about_relation `child`.
- Someone who is not on the trip (a sister who went somewhere, a colleague's advice) is `about: other`; extract their facts only when they matter for the visitor's trip, and never as the visitor's own.
- When the party changes ("the kids are staying with grandma, just the two of us"), return the new `travel_party` with the same subject and predicate as the known one.
- "Forget that my husband is vegetarian" retracts the known companion fact (same subject, predicate, value, about and about_relation).

Also never extract: booking references, flight status, delays, check-in times, refunds and cancellations of an existing booking, passport or visa numbers.
