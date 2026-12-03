# Experience Edge responses

These are synthetic responses in the shape of the Experience Edge Delivery API `search` query that `ExperienceEdgeCatalogSource` sends (`fields { name jsonValue }`):

- Field values arrive as `{ "value": ... }`.
- Linked items (multilist, droplink) arrive as objects with `id`, `name`, `displayName` and `fields`.
- Search results carry ids as 32 upper-case hex digits; linked items carry lower-case GUIDs with dashes. The tests prove the source joins the two forms.

The responses are invented, not recorded, because no demo environment exists yet (T4d.1, blocker B9). When the manual `sync-catalog --tenant travel` runs against the demo environment, replace them with recorded responses (no secrets, no personal data), and adjust the tests if the shape differs.
