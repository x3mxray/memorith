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

## License check

Every NuGet dependency, transitive ones included, must carry an allowed license ([ADR-0008](docs/adr/0008-license-guardrail.md)). CI runs the same scan as this script, which needs PowerShell (Windows PowerShell 5.1 or `pwsh` 7 on any OS):

```bash
pwsh scripts/license-check.ps1                                                  # scan Memorith.slnx; exit 0 = clean, 1 = violation, 2 = scan error
pwsh scripts/license-check.ps1 -Path build/license-fixture/LicenseFixture.csproj # the fixture must fail (FluentAssertions 8 is blocked)
```

The scan uses the [nuget-license](https://github.com/sensslen/nuget-license) local tool (Apache-2.0, pinned in `.config/dotnet-tools.json`). The policy is in `build/license-allowlist.json`:

- `allowedLicenses`: the allowed SPDX identifiers.
- `packageOverrides`: packages with no SPDX license metadata, each pinned to an exact version and given a reason.
- `blockedPackages`: package versions that are blocked whatever license they report (MassTransit 9+, MediatR 13+, AutoMapper 15+, FluentAssertions 8+).

## CI and container images

GitHub Actions ([.github/workflows/ci.yml](.github/workflows/ci.yml)) runs on every pull request and on every push to `main`:

1. Build and test: Release build (warnings are errors) and all tests, including the Testcontainers integration tests. TRX results are uploaded as the `test-results` artifact.
2. License scan: the scan above on the solution, then on the fixture, which must fail.
3. Container images (pushes to `main` only): `dotnet publish -t:PublishContainer` for Api, Workers and Admin, pushed to `ghcr.io/x3mxray/memorith-{api,workers,admin}` with the commit SHA and `latest` tags.

To build an image locally into Docker:

```bash
dotnet publish src/Memorith.Api -c Release --os linux --arch x64 -t:PublishContainer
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
