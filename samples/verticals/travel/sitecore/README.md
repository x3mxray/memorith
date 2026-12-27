# Skywings: memory traits in SitecoreAI (T4d.8)

This runbook sets up the SitecoreAI side of acts 3 to 5 in the demo: the home hero changes with what Memorith has learned. It uses the route chosen in ADR-0018:
1. Memorith's CDP Sync Worker sends a `MEMORITH_TRAITS` event, with the visitor's trait snapshot, to the visitor's browser id.
2. A Page builder custom condition reads the newest such event.
3. The Skywings personalize middleware picks the page variant.

There is no site code to write. Every step is in the SitecoreAI UI, apart from the checks at the end.

| File | What it is |
|---|---|
| [`conditions/memory-trait-event.js`](conditions/memory-trait-event.js) | The custom condition: true when the newest `MEMORITH_TRAITS` snapshot has `memoryTravelParty` equal to the chosen value (or holding it as a whole word) |
| [`personalizations/memory-traits.js`](personalizations/memory-traits.js) | The `memorith_traits` headless personalization, which returns a visitor's snapshots (for checking; on Live since 2026-12-09) |

## Current state (2026-12-10)

**Set up on the demo tenant and published.** The Skywings home page has two variants, both only on the Hero Banner:
- **Memory: family**, `12b47e78e26045f5ae553934b3aa6188` → `Family Banner`, "Your Family Summer, Sorted";
- **Memory: couple**, `b9db164f810c4abb96b3cbd5cdf1eaba` → `Couple Banner`, "Just the Two of You".

The team tested the family hero, the couple hero and the default hero after "forget" on the live site.

**The full chain passed on Vercel (2026-12-10),** with Memorith behind ngrok: a new visitor posted the persona's lines to the site's chat route.

| Line | Chat answer | Then |
|---|---|---|
| Act 2 | 5.4 s | Within about 11 s: `memoryTravelParty=family` on the profile and the family hero |
| Act 4 | 5.4 s | Within 7 s: `couple` and the couple hero |
| "Please forget who I am travelling with." | 2.9 s | Within 5 s: the key empty and the default hero |

When checking the HTML, look at the hero's `<h1>`: the page's `<title>` always shows the home item's own Title.

On another tenant, follow the steps below.

**Before the setup** (what the checks found):

- **The condition works on Live.** The Skywings home page (item `9b577491-9b01-4fe5-a4a1-ba193bb3bf81`) has one page variant, `96c45912026949c783b777dd3f0c64e5`, left over from spike S1. Its audience is this condition with *expected value* `family`, and the variant **hides the first Selected Destinations block**.
  - With a `family` snapshot for a test browser, Edge chose that variant, and Vercel served the page without the block (3 of 3 requests). An anonymous visitor got the default page.
  - After an empty snapshot ("forget this"), or after `couple`, Edge answered "No Matching Variant Found": only the newest snapshot counts.
- **The hero datasources are in the Skywings repository** (not yet deployed): `Data/Hero Banners/Family Banner` and `Data/Hero Banners/Couple Banner`, with their title, description and image. Cloud Portal's deploy pushes them (SCS, `CreateAndUpdate`).
- **Deploys don't touch the variants.** The personalization rules are stored on the home item, which isn't serialized. A deploy would overwrite only the two banner items, so edit their text in the repository, not in Page builder.

## Steps in SitecoreAI

Do these after a Cloud Portal deploy that includes the two banner items.

### 1. Remove the spike variant
In Page builder, open the Skywings home page and switch to **Personalize**. Delete the existing variant: it hides the destinations that act 3 reorders. Check that the custom condition itself stays in the condition library: the new variants reuse it.

### 2. Check the custom condition
In the condition library, open the condition made in spike S1 and compare its script with [`conditions/memory-trait-event.js`](conditions/memory-trait-event.js). If it is missing, create it from that file.
- Paste the script **without comments**: the editor rejects `//` lines as a syntax error.
- Keep the parameter line as it is: `[[expected value | enum(Family, Couple, Friends, Solo) | Family | { required: true }]]`. The values are the travel pack's four `memoryTravelParty` values; the script compares the whole value, ignoring case and surrounding spaces. In the demo organization the condition is *Treveler Type* (`treveler_type`), and it is the only Memorith condition (checked 2026-12-27). Act 6's agent picks `Friends` for the variant it creates.

### 3. Create the two variants
On the home page, in **Personalize**:

| Order | Variant name | Audience | Hero content |
|---|---|---|---|
| 1 | Memory: family | the custom condition, *expected value* = `family` | `Data/Hero Banners/Family Banner` |
| 2 | Memory: couple | the custom condition, *expected value* = `couple` | `Data/Hero Banners/Couple Banner` |

In each variant:
- select the Hero Banner and point it at the banner item (change its content item);
- change nothing else on the page. The other blocks (Selected Destinations, Deals) are reordered by Memorith itself and must stay visible.

A visitor has only one travel party value, so the two audiences never overlap.

### 4. Publish
Publish the home page, and the `Data/Hero Banners` folder with its children. Then check Edge Live:
- `layout(site:"skywings", routePath:"/", language:"en") { item { personalization { variantIds } } }` lists two variant ids, and not `96c45912…`;
- the hero component's `experiences` in the rendered layout name the two banner datasources.

Vercel serves static pages, so the first request after a publish may still get the old copy (ISR).

### 5. Optional: affinities
The demo tenant's destination pages are tagged (2026-12-10): `travelstyle` and `continent`; the table is in "C. Affinities" in the demo document (`docs/demo/travel-skywings.md`). For act 1, a home variant **Affinity: beach** uses the built-in **Top Affinity** condition (`travelstyle` = `beach`) with the hero on `Data/Hero Banners/Beach Banner`. Order it below Memory: family and Memory: couple, so a memory snapshot wins over the visitor's beach score.

## Checks

You need:
- a test browser id: the value of the `sc_<Live context id>` cookie after one visit to the live site. A `curl -D -` of the home page also shows it in `Set-Cookie`;
- `cdp-check` with `Cdp:Events:ContextId` (the Live context id) and `Cdp:Events:SiteId=skywings`. The AppHost passes them to the workers. Outside the AppHost, set them as `Cdp__Events__ContextId` and `Cdp__Events__SiteId`, and add `--no-build` while the AppHost runs.

1. **Family:**
   ```powershell
   dotnet run --no-build --project src/Memorith.Workers -- cdp-check --browser <browserId> --trait memoryTravelParty=family
   ```
   Within a few seconds, the page's flow chooses the family variant. The page-level flow's friendly id is `embedded_<page id without dashes>_en`:
   ```text
   POST https://edge-platform.sitecorecloud.io/v1/personalize/v2/callFlows?siteId=skywings
   x-sitecore-contextid: <Live context id>
   {"clientKey":"","channel":"web","pointOfSale":"default","browserId":"<browserId>","friendlyId":"embedded_9b5774919b014fe5a4a1ba193bb3bf81_en"}
   → {"variantId":"<family variant id>"}
   ```
   The live home page, requested with that cookie, shows "Your Family Summer, Sorted".
2. **Couple:** the same with `memoryTravelParty=couple` gives the couple variant and "Just the Two of You".
3. **Forget:** `memoryTravelParty=` (empty) gives `{"message":"No Matching Variant Found"}` and the default hero.
4. **The real chain** (acts 2 to 4 on Vercel, with the hosted Memorith of T4d.12): the act-2 chat line leads to the family hero on the next home page view. Act 4's line leads to the couple hero. "Forget this" on the travel party leads back to the default hero.

## Known limits

- **Timing:** the middleware runs the flow on every request to the page. From a laptop the call took 470 to 720 ms. The Content SDK's default timeouts (`PERSONALIZE_MIDDLEWARE_CDP_TIMEOUT`, `PERSONALIZE_MIDDLEWARE_EDGE_TIMEOUT`) are 400 ms, and **a timeout silently gives the default page**.
  - On Vercel the variant was served 3 of 3 times on 2026-12-10, so the calls from there were fast enough.
  - For the demo, both are `2000` on Vercel (set 2026-12-10).
- **Only the newest snapshot counts.** The script compares `createdAt` as strings. CDP writes nanoseconds with a varying number of digits, so two snapshots within the same second could compare wrongly. The worker sends one snapshot per memory change, so this is unlikely in the demo.
- **Sessions:** whether the condition sees every session of a returning visitor is still to be checked in rehearsals (architecture risk #25). If it sees only recent ones, an old snapshot can drop out of view.
- **Development builds** of Skywings send no Cloud SDK events. Test on a production build or on Vercel.
