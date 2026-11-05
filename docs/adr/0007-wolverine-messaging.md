# ADR-0007: Wolverine for messaging, with a pluggable transport

- Status: Proposed
- Date: 2026-11-05

## Context
Workers need durable queues, retries, a transactional outbox and ordered processing per guest. Local development should need no extra infrastructure. MassTransit v9+ is commercially licensed.

## Decision
Use **Wolverine** (MIT) with:
- The **PostgreSQL transport** locally and for small installs.
- **RabbitMQ** (MPL-2.0), **Azure Service Bus** or **Kafka** in production, selected by configuration.
- The transactional outbox on PostgreSQL.
- Messages partitioned / sessioned by `guestId`.

## Consequences
- The same handlers run in every environment.
- KEDA scales workers on queue depth for RabbitMQ, Azure Service Bus or Kafka.
