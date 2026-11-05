# ADR-0003: Microsoft.Extensions.AI as the LLM and embedding abstraction

- Status: Proposed
- Date: 2026-11-05

## Context
OpenAI is used today, but the provider must be substitutable (Azure OpenAI, Anthropic, Ollama / self-hosted, others).

## Decision
All model access goes through `IChatClient` and `IEmbeddingGenerator<string, Embedding<float>>` (MIT). Providers are registered by name from configuration, and the domain code depends only on these abstractions. Middleware handles logging, OpenTelemetry, caching, retries and budget enforcement.

## Consequences
- Switching provider is a configuration change, plus validation against the golden test set.
- Provider-specific features (e.g. OpenAI strict structured outputs) are reached through options. Where a feature is missing, output is validated against a JSON schema and retried as a fallback.
