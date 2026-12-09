# ADR-0018: Memory reaches the embedded CDP as `MEMORITH_TRAITS` events

- Status: Proposed
- Date: 2026-12-09
- Amends: [ADR-0016](0016-travel-demo-skywings.md) (integration point 2: the CDP guest data extension) and [ADR-0017](0017-cdp-trait-keys-camelcase.md) (top-N lists)

## Context
ADR-0016 planned for the CDP Sync Worker to write `memory*` keys into a guest data extension, which Page builder, CDP audiences and Personalize audiences would read. The demo organization has the CDP and personalization **embedded in SitecoreAI only** (architecture risk #23):
- there is no Guest REST API, so data extensions can't be written;
- SitecoreAI custom conditions see the visitor as `profile`, with no `guest` object, so they couldn't read data extensions anyway (risk #15).

The embedded CDP can be written in three ways (risk #25):
- **custom events** through the Edge proxy, keyed by the browser id: no credentials, and anonymous visitors work;
- **Profile import** into profile extensions: identified profiles only, asynchronous batches (about a minute in Sitecore's examples), one batch per environment at a time;
- **affinities**: scored by SitecoreAI from views of tagged pages, with no API to push them.

Spike S1 (T4.2, 2026-12-04) tested the first route on the Skywings tenant. A server-sent `MEMORITH_TRAITS` event showed on the visitor's profile at once, with `ext` stored as `customData.ext`, and a Page builder custom condition over `profile.sessions` (`samples/verticals/travel/sitecore/conditions/memory-trait-event.js`) switched the variant. The Profile import key and endpoint work (`GET /v1/batches`), but no record has been imported. Affinities haven't been tagged yet.

Since 2026-12-09 a profile can also be **read back** without credentials: Edge's `callFlows` runs a headless personalization's API response template over the visitor's profile (risk #23).

## Decision
1. **The default trait sink for a CDP embedded in SitecoreAI is `event`.** On each change of a guest's traits, the CDP Sync Worker sends one `MEMORITH_TRAITS` custom event through the Edge proxy, for the guest's most recent browser id (`identity_link` of kind `browser_id`). A Page builder custom condition reads the latest such event from `profile.sessions[].events[]`.
2. **The event carries the full snapshot.** `ext` holds every mapped trait that has a value. A key that was removed since the last sync is sent once as an empty string, so a condition that reads only the latest event can't see a stale value. The CDP limit is 50 `ext` attributes, so a pack's trait map must fit, removed keys included. Values are flat:
   - a top-N list is one string joined with `|` (this settles ADR-0017's open point for every sink);
   - a date is ISO 8601 in UTC;
   - a fact trait can list the `values` it may carry, so a condition compares exact values: a fact value becomes the first of them it contains as a whole word ("family 2+2" → `family`), and one with none of them is left out. Facts keep their own wording (the head count stays in memory); only the trait is reduced.
3. **The `dataExtension` sink stays** for standalone CDP tenants: it writes through the Guest REST API, addressed by the guest's `cdp_guest_ref` identity. It is used only for the recorded video segment (T4.2 step 4).
4. **`profileImport` is not built in T4.2.** It would show memory as a SitecoreAI feature (profile fields, the audience builder), but:
   - it needs an identified profile, so Memorith would first have to give each anonymous visitor a pseudonymous identifier;
   - its batches take about a minute, against the demo's 10-second budget.

   It stays proposed (demo document, setup B). Adopting it needs a new ADR that amends this one.
5. **Sinks are chosen by configuration:** `Cdp:Sinks` (a list), with a per-tenant override `Cdp:Tenants:{tenantId}:Sinks`. With no sink configured, the CdpSync role stays off and the head-side read (integration point 1) carries the personalization.
6. **Memorith never reads CDP to decide what to write.** It compares the projected traits with its own `cdp_sync_state` and calls the sinks only on a change. The `callFlows` read is a check for people: `cdp-check --browser <id> --read` runs the `memorith_traits` headless personalization (`samples/verticals/travel/sitecore/personalizations/memory-traits.js`). It is not part of the sync.
7. **Affinities are left to SitecoreAI.** Memorith doesn't write them; the demo may show them next to the memory traits if setup C shows them clearly.

## Consequences
- **Visible as an event, not a feature.** In the SitecoreAI UI, memory is an event in the visitor's session list, not a profile field. The demo shows the event and the variant it selects.
- **The browser id decides the profile.** A guest with no browser id link (for example an API-only guest) gets no event; its state stays unsynced, and the next change tries again.
  - After an identity merge, the latest browser id is the newest device's, so the snapshot lands on the profile in use.
  - The merge also changes the memory, so the next sync after it sends a new snapshot.
- **The condition reads sessions.** If SitecoreAI exposes only recent sessions to a condition, an old snapshot could drop out of view and the trait would disappear. To be checked during rehearsals (risk #25). A re-send on the guest's next session (warm-up) is the fix if it shows.
- **Ordering:** the sync runs on `MemoryChanged` in the guest's partition, so snapshots for one guest are sent in order.
- **Failures don't block memory:** a CDP failure is recorded on `cdp_sync_state` and retried by a timer. It never rolls back the profile update that handles the same message.
- **Erasure:** removing the traits on `GuestErased` belongs to T5.1. With the `event` sink this means sending a snapshot with every key empty. SitecoreAI keeps the old events in the profile's history.
- **Diagrams 01, 02, 13, 14 and 18** still show data extensions as the only route; T4.2 re-renders them with the sinks.
