# Memorith for Sitecore

Memorith is a self-hosted, permissively licensed visitor-memory and recommendation service for SitecoreAI sites of any business vertical. It learns facts about visitors from their behaviour and conversations and recommends items: products on a retail site, destinations and hotels on a travel site. Everything vertical-specific is configuration (a *vertical pack*). It integrates with Sitecore CDP, Sitecore Personalize, Sitecore Experience Edge and Sitecore Content Hub, and optionally with Sitecore OrderCloud.

- Architecture: [docs/architecture/solution-architecture.md](docs/architecture/solution-architecture.md)
- Decisions: [docs/adr/](docs/adr/)
- Phases and exit criteria: [docs/project-plan.md](docs/project-plan.md)
- Demo (travel, SitecoreAI Skywings site): [docs/demo/travel-skywings.md](docs/demo/travel-skywings.md)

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

Tests use xUnit v3 on Microsoft.Testing.Platform, so filter with `--filter-class` / `--filter-method` / `--filter-query`:

```bash
dotnet test --project tests/Memorith.Core.Tests --filter-class "*WriteCycle*"
```

## Developer commands

The commands below that touch the database need `ConnectionStrings__memorith` (copy it from a resource's environment in the Aspire dashboard).

```bash
# Database
dotnet run --project src/Memorith.Workers -- migrate                     # apply the EF Core migrations and exit
dotnet ef migrations add <Name> --project src/Memorith.Infrastructure    # new migration (design-time factory, no startup project needed)
dotnet run --project src/Memorith.Admin -- migrate                       # apply the admin identity migrations (schema admin_identity) and exit
dotnet ef migrations add <Name> --project src/Memorith.Admin --context AdminIdentityDbContext --output-dir Identity/Migrations

# Tenants, keys and data
dotnet run --project src/Memorith.Workers -- create-api-key --tenant <name> --name <client> [--scope events:write|memory:read|memory:write]...   # printed once; creates the tenant if new
dotnet run --project src/Memorith.Workers -- sync-catalog --tenant <name>          # one catalog sync now, print counts, exit
dotnet run --project src/Memorith.Workers -- compute-reco-data [--tenant <name>]   # recompute co_purchase + popular_items once

# LLM evaluation (real model calls, costs cents; never in CI)
dotnet run --project tests/Memorith.Evaluation -- ping --role Extraction
dotnet run --project tests/Memorith.Evaluation -- extraction --model gpt-5-nano [--prompt extraction.v1] [--cases "frag-*"] --verbose

# Recommendation engine benchmarks (manual, never in CI)
dotnet run -c Release --project tests/Memorith.Recommendations.Benchmarks -- --filter "*"
```

`Memorith.Evaluation` has its own user-secrets store for the model key: `dotnet user-secrets set "Ai:Providers:openai:ApiKey" <key> --project tests/Memorith.Evaluation` (or the environment variable `Ai__Providers__openai__ApiKey`). The golden-set format is described in [tests/Memorith.Evaluation/golden/extraction/README.md](tests/Memorith.Evaluation/golden/extraction/README.md).

The scheduled catalog sync is the CatalogSync worker role: set `Catalog__Sync__Enabled=true` and `Catalog__Sync__Tenant=<name>` on the Workers (interval `Catalog:Sync:Interval`, default 1 h).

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

## Run locally on Windows

The whole stack runs through the .NET Aspire AppHost. You need only the .NET SDK and Docker Desktop; the Aspire CLI is not required.

1. Start **Docker Desktop** and wait until the engine is running (`docker info` succeeds).
2. From the repository root:

   ```bash
   dotnet run --project src/Memorith.AppHost
   ```

3. Open the dashboard with the login URL printed on start (`Login to the dashboard at https://localhost:17170/login?t=...`).

What starts, in order:

| Resource | What it is |
|---|---|
| `postgres` | Container from `pgvector/pgvector:pg17`, data in the Docker volume `memorith-postgres-data`, database `memorith` |
| `migrator` | `Memorith.Workers migrate`: applies the EF Core migrations, then exits. Everything below waits for it to finish with exit code 0 |
| `api` | `Memorith.Api` on http://localhost:5125 (https://localhost:7204) |
| `workers` | `Memorith.Workers` in normal mode |
| `admin-migrator` | `Memorith.Admin migrate`: applies the admin identity migrations (schema `admin_identity`) after `migrator`, optionally creates the first admin (below), then exits. `admin` waits for it |
| `admin` | `Memorith.Admin` on http://localhost:5285 (https://localhost:7037); every page needs a staff sign-in |
| `valkey` | Only with `UseValkey=true` (see below), data in the volume `memorith-valkey-data` |

Every service exposes `/health/live` (the process is up) and `/health/ready` (all checks, database included). The Postgres password is generated on the first run and kept in the AppHost user-secrets (`Parameters:postgres-password`), so it stays valid for the data volume. If you delete those user-secrets, also delete the volume: `docker volume rm memorith-postgres-data`.

**Signing in to Admin.** The easiest way to get a first account is to give the AppHost a password; `admin-migrator` then creates the user `admin` (role Admin) once, if it doesn't exist, and never changes its password afterwards:

```bash
dotnet user-secrets set "Parameters:admin-password" "<at least 12 chars, upper, lower, digit>" --project src/Memorith.AppHost
dotnet user-secrets set "Parameters:admin-user" "alice" --project src/Memorith.AppHost    # optional, default "admin"
```

Then open the `admin` URL from the dashboard and sign in. Two-factor sign-in with an authenticator app can be turned on from your user name in the top bar. Other accounts (or one without the AppHost) come from `seed-admin`, pointed at the database (copy `ConnectionStrings__memorith` from the `admin` resource's environment in the dashboard):

```bash
export ConnectionStrings__memorith="Host=127.0.0.1;Port=<port>;Username=postgres;Password=<password>;Database=memorith"
dotnet run --project src/Memorith.Admin -- seed-admin --user bob --role Editor                 # prompts twice for the password
printf '%s\n' "$PASSWORD" | dotnet run --project src/Memorith.Admin -- seed-admin --user ci --role Viewer --password-stdin
MEMORITH_ADMIN_PASSWORD="$PASSWORD" dotnet run --project src/Memorith.Admin -- seed-admin --user dpo --role PrivacyOfficer
```

### Switches

| Switch | Default | Effect |
|---|---|---|
| `UseValkey` | `false` | `true` adds a Valkey container and passes `ConnectionStrings__valkey` and `Cache__L2=valkey` to Api, Workers and Admin |
| `Broker` | `postgres` | Passed to every service as `Messaging__Transport` (only `postgres` runs locally for now) |
| `UsePgAdmin` | `false` | `true` adds a pgAdmin container for Postgres |

They follow the Aspire parameter convention (`Parameters:<Name>`), so any configuration source works. Arguments go after `--`:

```bash
dotnet run --project src/Memorith.AppHost -- --UseValkey true                    # short form
dotnet run --project src/Memorith.AppHost -- --Parameters:UseValkey=true         # parameter form
dotnet run --project src/Memorith.AppHost -- --Parameters:Broker=rabbitmq
dotnet user-secrets set "Parameters:UseValkey" "true" --project src/Memorith.AppHost   # keep it on for this machine
```

The defaults live in `src/Memorith.AppHost/appsettings.json`; the environment variable `Parameters__UseValkey=true` works as well.

### Troubleshooting

- **Untrusted development certificate:** the dashboard and the https endpoints use the ASP.NET Core development certificate. Run `dotnet dev-certs https --trust` once, or use the `http` launch profile (`dotnet run --project src/Memorith.AppHost --launch-profile http`, dashboard on http://localhost:15170). Health probes use plain http, so they work either way.
- **Services stay in "Waiting" or show "FailedToStart":** open the `migrator` console logs in the dashboard; the services start only after it exits with code 0.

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

`CLAUDE.md` (AI-agent guidance) and `docs/implementation/agent-plan.md` (the task-by-task implementation plan) are kept locally and are not in the repository (see `.gitignore`).

## License

[MIT](LICENSE). Dependencies must carry permissive licenses only (see [ADR-0008](docs/adr/0008-license-guardrail.md)).
