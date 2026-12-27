# Last-Mile

[![CI](https://github.com/RyanAmmarKhodja/last-mile/actions/workflows/ci.yml/badge.svg)](https://github.com/RyanAmmarKhodja/last-mile/actions/workflows/ci.yml)

A delivery platform built as five .NET microservices. Clients send parcels, admins dispatch drivers, and everyone follows the vehicle live on a map.

I built it to learn how distributed systems behave in practice: events, service boundaries, authentication between services, and high-frequency GPS data.

![Architecture](assets/architecture.png)

## Run it

You need Docker with Compose v2, and Python 3.10+ for the driver simulator.

```bash
docker compose up -d --build
```

Open http://localhost and sign in as `admin@lastmile.local` / `Admin12345!` (local demo account). The [getting started guide](documents/getting-started.md) has the other accounts and a full delivery you can watch on the map.

## Services

| Service | Role |
|---|---|
| **AuthService** | Accounts, roles, RS256 JWTs, refresh tokens, service-to-service credentials |
| **ProfileService** | Admin and client profiles |
| **FleetService** | Drivers, vehicles, shifts and assignments |
| **ShipmentService** | Shipment lifecycle, from creation to delivery |
| **FleetTrackingService** | GPS ingestion, live positions, location history |
| **mile-portal** | React and TypeScript web app with MapLibre |

NGINX is the single entry point. It routes requests, checks tokens with AuthService, and rate-limits public tracking.

**Stack:** .NET 10, PostgreSQL/PostGIS, Redis, Kafka with Schema Registry, NGINX, React 19, Docker Compose

## Design choices

- **One database per service.** Services share data through APIs and events, never through each other's tables.
- **Transactional outbox.** Events are saved in the same transaction as the business change, then relayed to Kafka. If the broker is down, they wait.
- **Redis for live positions, PostGIS for history.** Current positions are read from memory. Checkpoints go to a table partitioned by day, and old partitions are dropped.
- **Server-Sent Events for the live map.** Updates only flow from server to browser, so WebSockets weren't needed. The portal falls back to polling.

## Tests

ShipmentService has unit tests. The other services don't have automated tests yet.

```bash
dotnet test LastMile.slnx
```

## Documentation

- [Getting started](documents/getting-started.md)
- [Product requirements](documents/product-requirements-document.md)
- [High-level architecture](documents/high-level-architecture.md)
- [Kafka architecture](documents/kafka-architecture.md)
- [Data model](documents/data-model.md)
