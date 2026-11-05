# ADR-0012: Blazor Web App for the admin panel

- Status: Proposed
- Date: 2026-11-05

## Context
Staff need to see the facts stored for each shopper and to test recommendations and extraction safely. A playground is only useful if it behaves exactly like production. A separate front-end stack would add a second build pipeline and would have to reimplement or proxy the engine logic.

## Decision
- Build **Memorith Admin** as a **Blazor Web App** (MIT) with interactive server rendering, in the same .NET solution.
- It references `Memorith.Core`, `Memorith.Core.Recommendations` and the extraction pipeline and calls them **in-process**.
- Modules: guest explorer, recommendation playground, extraction playground, personas, ops overview.
- **Dry runs:** playground runs on real guests use a read-only unit of work and a no-op message publisher. They write only `admin_access_log`, with no fact, profile, cache or CDP side effects. Tests enforce this.
- It is deployed as its own container and is not publicly exposed by default.
- A **Sitecore Marketplace app** that shows guest facts inside the SitecoreAI portal is planned for a later phase. It will use a read-only `/admin/v1` API, not the Blazor UI.

## Consequences
- One language and toolchain. The playground can't drift from production logic.
- Interactive server rendering keeps a SignalR connection per open tab. That's fine for staff use (tens of users), but it is the reason the admin panel is separate from the high-traffic Memory API.
- UI component tests use bUnit (MIT).
