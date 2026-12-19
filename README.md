# Event-driven order matching — work in progress

Portfolio exchange simulator using fictional ALFA and BETA symbols. **This is an incomplete implementation, not an end-to-end microservices system.**

Implemented: deterministic domain book with sorted price levels, FIFO linked lists, constant-time cancellation lookup, resting-price executions, partial fills, limit GTC and market IOC; SQL-backed asynchronous acceptance endpoint with serializable client-key conflict detection; basic xUnit coverage.

## Build and test

Requires .NET 10 SDK (LTS; https://dotnet.microsoft.com/en-us/platform/support/policy).

```powershell
dotnet restore
dotnet build
dotnet test
```

## Acceptance API

Create a local SQL Server database and execute `sql/001-init.sql` against it. Set a connection string through the environment, never in tracked files:

```powershell
$env:ConnectionStrings__Exchange = '<your-local-SQL-connection-string>'
dotnet run --project src/Exchange.Service
```

POST `/orders` with `Idempotency-Key` header and JSON `{ "symbol":"ALFA", "side":0, "kind":0, "quantity":10, "price":12.50 }`. Side 0=buy, 1=sell; kind 0=limit, 1=market. Market price must be null. GET `/commands/{id}` reports durable acceptance only. `/health` checks process liveness; `/ready` checks SQL connectivity.

HTTP 202 means durable acceptance. The separate engine container publishes pending SQL commands to RabbitMQ and processes durable wakeups. GET /orders/{id} exposes committed order state; GET /executions exposes executions; POST /orders/{id}/cancel accepts a cancellation with an Idempotency-Key.

## Intended architecture (not yet implemented)

```mermaid
flowchart LR
  API[Order API] --> SQL[(SQL Server commands and outbox)]
  SQL --> Relay[Outbox relay]
  Relay --> MQ[RabbitMQ]
  MQ --> Engine[Matching worker]
  Engine --> SQL
  SQL --> Projection[Market data worker]
  Projection --> Redis[(Redis snapshots)]
  Projection --> SSE[Live updates]
```

## Verification and outstanding work

Initial `dotnet build` succeeded. Seven xUnit cases passed (one template test plus six matching cases), including 1,000 seeded submissions. Docker is available. SQL Server, RabbitMQ, and Redis containers passed health checks; local schema initialization succeeded. Full matching integration tests and demo remain missing.

Missing: matching worker, transactional outbox, durable per-symbol sequencing, execution/order persistence, replay recovery, RabbitMQ delivery/deduplication/DLQ, Redis versioned projection, live updates, cancellation/status/history HTTP endpoints, OpenAPI, CI infrastructure tests, and deterministic API/restart demo. NSubstitute and infrastructure client packages are present but not yet exercised. No performance claims.

## Docker local environment

Copy `.env.example` to `.env` and replace both password placeholders. Keep `.env` private. From PowerShell:

```powershell
./scripts/init-local.ps1
docker compose up -d --build api
./scripts/smoke-acceptance.ps1
docker compose down
```

The initialization script safely creates the Exchange database and command table if absent. It does not drop data. SQL is published at 15433, AMQP at 15672, RabbitMQ management at 15673, Redis at 16379, API at 51880, all bound to loopback. Existing services on standard ports are left alone. Container volumes preserve SQL and RabbitMQ state. The API image runs as the .NET app user. Compose includes a matching worker; the market-data worker remains missing.

## Current matching pipeline increment

The engine uses a database application lock shared with acceptance transactions to establish a committed global sequence (stronger serialization than per-symbol sequencing). Pending command rows act as an outbox; confirmed persistent publication precedes marking Published. SQL remains authoritative. Each delivery replays committed command history into fresh books, then atomically saves order/execution JSON and processing flags before acknowledging. A duplicate delivery recomputes identical results instead of appending executions. Execution identity is the command ID plus fill index. Replay on each attempt prevents memory divergence after uncertain commits.

Verified locally: Docker release build; seven unit tests; SQL acceptance/idempotency smoke; RabbitMQ matching with FIFO, partial fills and cancellation; restart followed by replay preserved execution identifiers and quantities. Run `./scripts/smoke-matching.ps1` on a clean BETA book; this script intentionally leaves no new resting BETA orders after success.

Limitations: full-history replay on every delivery is inefficient; global locking limits throughput. Order/execution persistence uses a JSON document rather than normalized tables. Commands report Accepted through the command endpoint even after processing. Cancel outcome details, poison-command handling, bounded retries/DLQ, publisher batching, dedicated service projects, versioned Redis projections, live updates, OpenAPI, and expanded automated integration coverage remain unfinished. The older intended-architecture and missing-feature lists describe the original scope; this section records the latest implemented increment. No paid hosting was provisioned.
