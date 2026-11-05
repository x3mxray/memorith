# ADR-0002: .NET Aspire for local orchestration and deployment publishing

- Status: Proposed
- Date: 2026-11-05

## Context
Hosting must be easy everywhere: a local Windows machine today, and Docker Compose or Kubernetes / any cloud later.

## Decision
Use **.NET Aspire** (MIT). The AppHost describes the API, the workers, Postgres/pgvector, the optional Valkey cache and the broker.
- `dotnet run --project src/Memorith.AppHost` starts everything locally on Docker Desktop, with a dashboard.
- `aspire publish` generates Docker Compose and Kubernetes manifests.
- A hand-maintained **Helm chart** in `deploy/helm` is the production path, so we don't depend on Aspire's publishers.
- Container images are built with `dotnet publish /t:PublishContainer`.

## Consequences
- One topology definition from development to production; OpenTelemetry, health checks and resilience come built in through ServiceDefaults.
- The Helm chart must be kept in step with the AppHost; CI renders both and compares them.
