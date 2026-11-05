# ADR-0005: PostgreSQL + pgvector as the system of record and vector store

- Status: Proposed
- Date: 2026-11-05

## Context
We need durable relational data (guests, facts, audit, products) and vector search (facts, products). Every component must be permissively licensed and available both as a managed service and self-hosted.

## Decision
Use **PostgreSQL 17 + pgvector** (PostgreSQL License) with HNSW indexes. Data access uses EF Core + Npgsql; vector operations go through `Microsoft.Extensions.VectorData`.

## Consequences
- One database means transactional writes across facts, audit and the outbox.
- Managed offerings exist on Azure, AWS and GCP.
- For very large tenants, the vector index can move to **Qdrant** (Apache-2.0) or **Weaviate** (BSD-3) by swapping the VectorData connector, with Postgres remaining the source of truth.
