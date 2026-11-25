# ADR-0015: Business-neutral core with vertical packs

- Status: Proposed
- Date: 2026-11-25

## Context
Memorith was designed against an e-commerce site: a Sitecore OrderCloud fragrance catalog, retail examples (brands, shoe sizes, budgets), order signals and co-purchase. The first public demo is now a **travel** site instead ([ADR-0016](0016-travel-demo-skywings.md)), and later clients may run any kind of SitecoreAI site. Memorith should work whatever the site sells.

An audit of the code and documents (2026-11-25) found two kinds of retail bias:
- **Wording**, in every document, diagram and prompt: "shopper", "product", "order", Nike, shoe sizes, fragrance notes. This is easy to fix.
- **Retail logic that cannot be configured:**
  - the "online shopper" framing of `extraction.v2` and its predicate enum (`shops_for`, `owns`), in `FactExtractor`;
  - the order-status phrases of the extraction pre-filter;
  - built-in budget and size rules in `GuestProfileComposer`;
  - the explanation keys (`reason.bought_together`, ...);
  - the CDP trait names (`sm_shoeSize`, ...);
  - a single item shape (one `product` table, no item kinds, no relation between items).

Some parts are already neutral:
- the catalog field map ([ADR-0014](0014-flexible-product-schema.md));
- the fact model (type, subject, predicate, value, validity);
- the write cycle;
- the engine's scoring and filters;
- the per-tenant and per-slot weights.

What is missing is a way to say, per site, **what to listen for** in text, **how facts change recommendations**, and **what to send to CDP**.

## Decision
1. **A vertical pack** is a named, versioned bundle of configuration, plus one prompt fragment, that holds everything vertical-specific:
   - **Domain:** a short description of the site and what the facts are used for, plus the subject vocabulary with examples. This goes into the prompt fragment.
   - **Predicates:** the allowed predicates, each with a meaning that the code understands:
     - `positive` (prefers, likes, wants);
     - `negative` (avoids);
     - `state` (single-valued, such as `is`);
     - `experienced` (owns, visited: the item is "already had").

     The extraction JSON schema's predicate enum is built from this list.
   - **Facts about other people:** the policy for them (`drop`, `context` (retail gifting) or `companion` (travel party)).
   - **Pre-filter phrases:** service-status phrases (order status, booking status, delivery, refund) that the pre-filter skips. These are plain phrases matched in linear time, never regexes from configuration.
   - **Item kinds:** the kinds of catalog item (`product`; `destination`, `hotel`), each with its own field-map overrides.
   - **Event kind aliases:** for example `ORDER_CHECKOUT` → `ORDER`, `BOOKING` → `ORDER`, `CONFIRM` → `CHECKOUT`.
   - **Fact rules:** "when the guest has a fact matching X, require / exclude / boost items whose attribute matches Y, and explain it as Z".
   - **Explanation texts:** keys and default texts.
   - **CDP trait map:** which facts and aggregates become which `memory_*` keys.
2. **Selection:**
   - `Vertical:Pack` sets the pack, and `Vertical:Tenants:{tenantId}:Pack` overrides it per tenant.
   - Any value in a pack can be overridden by normal configuration (appsettings, environment, user-secrets), like every other section.
   - The built-in packs are `retail`, which reproduces today's behaviour exactly, and `travel`.
   - Custom packs load from a configured folder (`Vertical:PacksPath`). A new vertical is a new pack, not new code.
3. **Prompts:**
   - `extraction.v3.md` is a generic template. The pack's fragment (`verticals/{pack}.v{n}.md`) is inserted into the system message, so the prefix stays constant per pack and provider prompt caching still works.
   - The audit actor records both versions, for example `gpt-5-mini/extraction.v3+travel.v1`.
   - Fragments follow the prompt rule: a changed fragment is a new file.
4. **Facts about other people:**
   - The extraction schema gains `about`: `self`, `companion` or `other`, with an optional relation such as `partner` or `child`.
   - The pack's policy decides what the profile builder does with each value.

   This replaces the retail-only `gifting_for` idea from T2.8.
5. **Internal names stay.** The table `product`, the identifier `sku`, `ProductData` and `ProductSnapshot` remain the code names for "catalog item" and "item id". Renaming them would touch every layer for no behavioural gain. The documents define the terms once (glossary), and the public API only **adds** fields (`itemId`, `kind`); it never renames them.
6. **Retail-only logic stays, switched by the pack:**
   - co-purchase and the stock / price live filter apply only when the pack maps or enables them;
   - built-in budget and size parsing stay, used by the retail pack.

## Consequences
- **Onboarding:** a new site of a known vertical is onboarded through configuration only. A new vertical needs a pack and a golden set, but no code change.
- **Evaluation:** each pack has its own extraction golden set and hold-out set. Prompt quality is measured per pack (`evaluation extraction --pack travel`).
- **Testing:** the retail pack must keep every existing test green, which guards the refactor.
- **Data model:**
  - `memory_fact.about` and `about_relation`;
  - `product.kind`;
  - both columns nullable and additive.
- **Config validation:** a misconfigured fact rule can silently do nothing. Packs are validated at startup (unknown predicate, attribute or item kind → startup error), and the admin playground shows which rules fired.
- **Related decisions:** ADR-0014 still holds. This ADR extends it with item kinds and does not replace it.
