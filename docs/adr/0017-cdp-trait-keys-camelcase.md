# ADR-0017: CDP trait keys are camelCase with the prefix `memory`

- Status: Proposed
- Date: 2026-12-03
- Amends: [ADR-0015](0015-vertical-packs.md) (CDP trait map) and [ADR-0016](0016-travel-demo-skywings.md) (integration point 2), which name the keys `memory_*`

## Context
The CDP Sync Worker writes Memorith's traits into a guest data extension (architecture §6.2). Until now the documents named the keys `memory_*` (`memory_travelParty`), with `Cdp:Traits:Prefix` defaulting to `memory_`.

T4.1 checked the current Sitecore CDP Guest REST API v2.1 (the OpenAPI document at api-docs.sitecore.com, 2026-12-03). Its rules for data-extension keys:
- keys must be **alphanumeric** (`A–Z`, `a–z`, `0–9`) and **camelCase**, so an underscore is not allowed;
- keys must be unique across all of a guest's data extensions;
- at most 100 key-value pairs per extension and at most six extensions per guest, named `ext`, `ext1` … `ext5`;
- values are flat: string, boolean, integer or floating-point.

So `memory_travelParty` would be rejected.

## Decision
1. A trait key is the prefix followed by the trait name with its first letter upper case: prefix `memory` + `travelParty` → `memoryTravelParty` (`CdpKeys.Compose`). `Cdp:Traits:Prefix` defaults to `memory`. The pack's trait names stay as they are (`travelParty`, `diet`, …).
2. Memorith writes to one configurable extension, `Cdp:DataExtension` (default `ext`). Use one that no other system writes to, because keys must be unique across a guest's extensions anyway.
3. Keys and values are validated before any call (`CdpKeys.IsValid`, `CdpKeys.IsValidValue`), so a bad trait map fails in Memorith, with the key named, instead of as a CDP 400.
4. In documents and Page builder conditions the family is written `memory*` (for example the audience `memoryTravelParty = family`).

## Consequences
- The travel keys are `memoryTravelParty`, `memoryDiet`, `memorySeason`, `memoryMaxLayover`, `memoryOccasion`, `memoryLastMemoryUpdate`; the retail keys follow the same pattern.
- A top-N list (preferred brands) can't be stored as an array: it is a delimited string, or numbered keys. T4.2 decides, within the 100-key limit.
- Diagrams 01, 02, 13, 14 and 18 still show `memory_*`; T4.2 re-renders them. The accepted ADRs keep their wording; this ADR amends them.
