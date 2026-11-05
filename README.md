# Memorith for Sitecore

Memorith is a self-hosted, permissively licensed shopper-memory and product-recommendation service for SitecoreAI e-commerce sites. It learns facts about shoppers from their behaviour and conversations, recommends products, and integrates with Sitecore CDP, Sitecore Personalize, Sitecore OrderCloud and Sitecore Content Hub.

- Architecture: [docs/architecture/solution-architecture.md](docs/architecture/solution-architecture.md)
- Decisions: [docs/adr/](docs/adr/)
- Implementation plan: [docs/implementation/agent-plan.md](docs/implementation/agent-plan.md)

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (the exact version is pinned in `global.json`; later feature bands roll forward)
- [Docker Desktop](https://www.docker.com/products/docker-desktop/) (for the local stack and the integration tests)

Check the SDK from the repository root:

```bash
dotnet --version
```

## Build and test

```bash
dotnet build Memorith.slnx     # warnings are errors
dotnet test Memorith.slnx      # integration tests need Docker running
```

## Run locally

The whole stack (API, workers, admin panel and Postgres with pgvector) runs through the .NET Aspire AppHost, which prints the dashboard URL on start:

```bash
dotnet run --project src/Memorith.AppHost
```

The AppHost wiring is still being built (task T0.3), so for now it starts an empty application model.

Secrets for local runs (for example the OpenAI key) go in user-secrets on the AppHost, never in `appsettings*.json`:

```bash
dotnet user-secrets set "Ai:Providers:openai:ApiKey" "<key>" --project src/Memorith.AppHost
```

## Repository layout

```
src/     application projects (AppHost, Api, Workers, Admin, Core, Infrastructure, connectors)
tests/   unit, integration, admin and evaluation projects, plus the shared TestKit
docs/    architecture, ADRs, plans and diagrams
```

## License

[MIT](LICENSE). Dependencies must carry permissive licenses only (see [ADR-0008](docs/adr/0008-license-guardrail.md)).
