# ADR-0001: .NET 10 (LTS) and ASP.NET Core as the runtime

- Status: Proposed
- Date: 2026-11-05

## Context
The service must handle high traffic with low latency, run on Windows, Linux containers and Kubernetes, and be maintainable by a Sitecore-focused team. It needs clients for Sitecore OrderCloud and the Sitecore REST APIs, plus a mature LLM abstraction.

## Decision
Use **.NET 10 (LTS)**. Minimal APIs (ASP.NET Core) serve HTTP, and worker services handle background roles. Services are stateless; state lives in PostgreSQL (with an optional Valkey cache).

## Consequences
- High throughput and low memory use per pod.
- An official Sitecore OrderCloud .NET SDK, and first-class `Microsoft.Extensions.AI` and `Microsoft.Extensions.VectorData`.
- Familiar to Sitecore teams.
- The Next.js head integration remains a small TypeScript sample (`samples/head-integration`).
