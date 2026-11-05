# ADR-0008: License guardrail: permissive licenses only

- Status: Proposed
- Date: 2026-11-05

## Context
The product must carry no paid or restrictive license obligations.

## Decision
- **Allowed:** MIT, Apache-2.0, BSD-2/3, PostgreSQL, MPL-2.0 (unmodified use), ISC.
- **Disallowed** (among others): MassTransit v9+, MediatR v13+, AutoMapper v15+, FluentAssertions v8+, Redis 7.4+, and anything under SSPL, BSL, RSAL, AGPL or a commercial license.
- CI runs a NuGet and container license scan and fails the build on a disallowed license.

## Consequences
- Use the built-in DI and handlers instead of MediatR, write mappings by hand or use Mapster (MIT) instead of AutoMapper, and use Shouldly (BSD) or plain xUnit asserts for tests.
