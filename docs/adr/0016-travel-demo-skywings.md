# ADR-0016: Travel demo on the SitecoreAI Skywings site

- Status: Proposed
- Date: 2026-11-25

## Context
The demo is for a talk on how AI memory makes SitecoreAI + Sitecore CDP + Sitecore Personalize personalization better. The team has full SitecoreAI, CDP and Personalize licences.

There is no public e-commerce demo (cart, checkout) built on SitecoreAI with the Content SDK:
- PLAY! Shop / `Sitecore.Demo.Edge` targets XM 10.4 + JSS + OrderCloud and would have to be ported.
- The SYNC starter (`Sitecore/xmcloud-starter-js`, `kit-nextjs-product-listing`) has products but no transactions.

`Sitecore/sai-example-industry-verticals` ships a **travel** site, **Skywings** (an airline), in `industry-verticals/travel`. It uses:
- Content SDK `@sitecore-content-sdk/nextjs` ^1.2;
- Cloud SDK events;
- Next.js 15 with the pages router.

Its content includes destinations, hotels, deals and articles. Travel suits a memory demo: the path to a purchase is long, much of what matters comes from conversation (who travels, diet, past trips, constraints, occasion), and the demo needs no transaction.

Details: [docs/demo/travel-skywings.md](../demo/travel-skywings.md) and the original notes in [docs/ai-memory-demo-context.md](../ai-memory-demo-context.md).

## Decision
1. **The demo site** is Skywings, deployed from its own repository created from the template, to a non-production SitecoreAI environment (`ai-memory-demo`), with the head on Vercel. Memorith runs with the **travel pack** ([ADR-0015](0015-vertical-packs.md)).
2. **The catalog** is the site's own content: destinations and hotels, read from **Sitecore Experience Edge** (GraphQL Delivery API) by a new catalog source. A synthetic travel fixture in `samples/catalog/travel/` serves tests. Sitecore OrderCloud is no longer on the critical path; it stays an optional connector of the retail pack (P6).
3. **Integration points**, in order of reliance for the demo:
   1. **Head reads Memorith server-side:** a middleware / server route in the Next.js head reads facts and recommendations for the Cloud SDK guest and passes them to the components. The API key never reaches the browser.
   2. **CDP guest data extension:** the CDP Sync Worker writes `memory_*` keys. CDP audiences, Personalize audiences and Page builder variants use them, with no further integration.
   3. **Personalize decision model → Data Systems connection to Memorith:** a Data Systems connection cannot use `${guest.*}` in its URL, headers or body. It is kept only if a way to pass the guest is verified (T4.4); otherwise point 2 replaces it.
   4. **Triggered experience / webhook:** a Personalize event (for example `ORDER_CHECKOUT`) asks Memorith for a profile refresh.
4. **A conversation path:** `POST /v1/assistant/{guestRef}/turns` answers the site's travel-consultant chat through a new `Assistant` model role. It reads the guest's facts as context, and it stores the visitor's message as a CHAT signal through the normal intake, so consent, dedupe and extraction all apply. It is a write path. The rule "no LLM call on the recommendations read path" is unchanged.
5. **The Memory Inspector** shown next to the site is a live mode of the Admin guest explorer: staff sign-in, `admin_access_log`, and no API key in a browser.
6. **Marketer agent act:** Claude with Sitecore's Marketer MCP plus a small Memorith MCP server that exposes **aggregate** memory segments only, with a minimum group size.

## Consequences
- **New Memorith work** (agent plan, phases P3c and P4d):
  - vertical packs, item kinds and fact rules;
  - the Experience Edge source;
  - the assistant endpoint;
  - the live inspector;
  - insights and MCP;
  - demo reset tooling.
- **New work in the Skywings repository:**
  - content changes: flight times from DXB, direct flights, hotel suitability fields, the Maldives;
  - the chat widget;
  - ranked listings;
  - the "Why we suggest this" block;
  - a demo login that sends IDENTITY.
- **Moves onto the demo's critical path:** CDP access (B4), now available through the demo environment, and the GDPR erasure flow (T5.1), needed by the reset script.
- **Constraints to respect:**
  - Cloud SDK sends events only in a production build in normal mode, so demo rehearsals run `npm run build && npm run next:start` or the Vercel build.
  - Skywings stays on Content SDK 1.x (pages router, `middleware.ts`) until after the demo. The 2.0 upgrade (`proxy.ts`) is a separate change.
- **Personalize risk:** if the Personalize connection cannot carry the guest, recommendations reach Personalize only through traits. Variants are then chosen by audience, and the ranked lists come from the head's server-side read.
