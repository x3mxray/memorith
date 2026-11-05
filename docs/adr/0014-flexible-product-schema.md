# ADR-0014: Flexible product schema: one required identifier, promoted fields, the rest as attributes

- Status: Proposed
- Date: 2026-11-05

## Context
Product feeds differ between clients and change over time. The first sample (a Sitecore OrderCloud + Sitecore Content Hub export of 220 fragrance products) is a flat JSON array:
- Generic fields: `sku`, `name`, `description`, `url`, `image`, `price`, `salePrice`, `currency`, `isActive`, `brand`, `categories`.
- Domain fields: `olfactoryFamily`, `topNote`, `middleNote`, `baseNote`, `fragranceType`, `collection`, `origin`.
- Several values are comma-separated lists, many are empty strings, and there is no stock field.

Another client would have sizes, colours or materials instead. A fixed product schema would need a migration and a code change for each client.

## Decision
- **The only required field is the product identifier** (`sku` by default; the source field name is configurable). A product without it is reported and skipped.
- **Promoted fields:** a small set of well-known fields gets typed columns because the engine filters or scores on them:
  - `name`, `description`, `brand`, `categories[]`
  - `price`, `sale_price`, `currency`
  - `url`, `image_url`
  - `is_active`, `in_stock`
  
  All are optional. Each is mapped from a source field (or a JSON path) in the tenant's catalog field map. A missing promoted field means "unknown", not "false". For example, `in_stock = null` counts as available.
- **Everything else is kept in `attributes jsonb`**, with its original names. Empty strings and nulls are dropped. Values listed as `split` fields in the map (for example `categories`, `olfactoryFamily`) become string arrays.
- **Per tenant, in configuration:**
  - The **embedding text** is built from a list of fields. By default it uses the name, brand, categories and description, plus every string attribute in the list.
  - **Filterable attributes** are the attributes that facts, filters and the admin playground may refer to (for example "prefers Ambery fragrances" matches `attributes.olfactoryFamily`).
- **The `content_hash` covers the normalized product**, so a change to any field the hash includes triggers re-embedding. Re-embedding happens only when the embedding text changes.
- **Inactive products** (`is_active = false`) are stored but never recommended.

## Consequences
- A new client's feed is onboarded through configuration only, with no migration.
- The recommendation engine relies only on promoted fields plus configured filterable attributes, so its code stays domain-neutral.
- Attribute queries use jsonb (GIN index on `attributes`). Attributes that become hot filters can be promoted later.
- Locale-specific feeds (the same SKU in several languages) aren't modelled yet: the key is `(tenant_id, sku)`. This is listed as an open question.
