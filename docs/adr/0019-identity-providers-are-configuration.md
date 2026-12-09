# ADR-0019: Identity providers are configuration

- Status: Proposed
- Date: 2026-12-09
- Amends: architecture §6.3 (event intake) and §6.4 (identity); the T2.1 / T2.2 identity kinds

## Context
A guest is linked to external identifiers in `identity_link` (`kind`, `value`); a shared identifier merges two guests (§6.4). Until now the kinds were a fixed enum: `browser_id`, `cdp_guest_ref`, `ordercloud_user` and `email_sha256`. Intake read only `email` (hashed into `emailSha256`), the Ingestion Worker only `emailSha256` and `data.ordercloudUserId`, and `guestRefKind` on the API was an enum with the same values.

Skywings identifies visitors by `email` and `membershipId`, the providers of its SitecoreAI identity rules (risk #25). Another site will have a loyalty number, a booking-engine customer id or a commerce user id. Which identities a site uses is a property of that site, not of Memorith, and ADR-0015 already keeps business specifics out of code. OrderCloud was the only login known to the code, and only because retail came first.

## Decision
1. **Two kinds stay built in:** `browser_id` (Cloud SDK) and `cdp_guest_ref` (CDP). They are Sitecore's anonymous keys and the CDP sync addresses guests by them, so they belong to the integration, not to a site.
2. **Every other identity is an identity provider, defined in configuration:** `Identity:Providers:{name}`, replaced as a whole for one tenant by `Identity:Tenants:{tenantId}:Providers`. A provider has:
   - `Hash`: `None` (default) or `Sha256` (trimmed and lower-cased first, lower-case hex). A provider named `email` must use `Sha256`, so the privacy rule "emails only as SHA-256 hashes" can't be configured away. An id that already is a SHA-256 hex digest (64 hex digits, any case) is kept, lower-cased, not hashed again: a site that hashes the trimmed, lower-cased email itself, so the plain address never leaves its server, gets the same stored value as one that sends the address (added 2026-12-10, found by Skywings S4). An unhashed provider's id that contains an email address is rejected.
   - `DataMember` (optional): an event `data` member that also carries it (retail `ordercloudUserId`), for heads that already send it there.

   Names follow the Cloud SDK / SitecoreAI providers (`email`, `membershipId`), at most 64 characters, letters, digits and `_`. The options are validated on start.
3. **Wire format:** an event carries `identifiers: [{ "provider": "...", "id": "..." }]`, the shape of Cloud SDK's IDENTITY event, so a head forwards it as is. `email` stays as shorthand for `{ "provider": "email", "id": ... }`. An unknown provider fails validation (400), as an unknown event kind does. `guestRefKind` on every endpoint is a string resolved per tenant: a built-in kind or a provider; a hashed provider's ref is hashed before the lookup.
4. **Intake does the work:** it hashes what must be hashed and stores `identifiers` (provider and stored value) in `signal.payload`; no plain email is ever stored. The Ingestion Worker links whatever `identifiers` a signal carries and needs no identity configuration. A guest with any provider identity counts as known (OnReturn releases).
5. **Storage:** `identity_link.kind` holds the provider name (up to 64 characters); `IdentityLinked.Kind` is that string. Existing rows are renamed `email_sha256` → `email` and `ordercloud_user` → `ordercloud`.
6. **Defaults:** the Api's `appsettings.json` defines `email` (Sha256). The retail sample settings add `ordercloud` (`DataMember: ordercloudUserId`), the travel settings `membershipId`.

## Consequences
- A site's logins are a settings change: Skywings' demo login sends `identifiers` with `email` and `membershipId`, and a second device merges into the first through either.
- `guestRefKind` values `ordercloud_user` and the stored `email_sha256` change name. Nothing outside this repository used them (Skywings sends only `browser_id`).
- A removed provider leaves its links in place; they still merge and resolve, but new events can't name it.
- Erasure (T5.1) deletes `identity_link` rows whatever their kind.
- If Memorith later sends identities to CDP (profile import, ADR-0018), the provider names are already the ones SitecoreAI's identity rules use.
