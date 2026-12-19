# Event-Driven Order Matching

A portfolio exchange simulator for fictional ALFA and BETA symbols. C#/.NET 10, SQL Server, RabbitMQ, Redis, xUnit, NSubstitute, and Docker Compose. No brokerage or real-money integration.

## Project at a glance

| Engineering focus | Implementation |
|---|---|
| Matching correctness | Best-price selection, FIFO queues, resting-price executions, partial fills, market IOC |
| Reliable processing | SQL command outbox, RabbitMQ confirms, idempotency, replay recovery, bounded retries |
| Market data | Versioned Redis snapshots and live SSE; rebuildable from SQL |
| Evidence | 16 tests passed locally, including real disposable SQL/RabbitMQ/Redis integration and poison-command handling |

**Start here:** [Run the demo](#run-locally) · [Verification evidence](docs/verification.md) · [Reliability model](docs/reliability.md) · [Interview guide](docs/interview-guide.md)

Three processes share one application image with explicit roles: Order API owns command acceptance and status/history queries; Engine owns matching and durable results; Market Data owns Redis projection and SSE. The domain library has no infrastructure dependencies.

```mermaid
flowchart LR
  Client --> API[Order API :51880]
  API --> SQL[(SQL Server)]
  SQL --> Engine[Matching engine and outbox relay]
  Engine --> Rabbit[RabbitMQ commands and market events]
  Rabbit --> Engine
  Engine --> SQL
  Rabbit --> Market[Market Data :51881]
  SQL -. restart rebuild .-> Market
  Market --> Redis[(Redis)]
  Market --> SSE[Book snapshots and SSE]
```

## Run locally

Requires Docker Desktop with Linux containers and .NET 10 SDK for host builds. Use a supported .NET 10 patch: https://dotnet.microsoft.com/en-us/platform/support/policy.

PowerShell:

```powershell
Copy-Item .env.example .env
# Edit .env: replace both password placeholders. Keep it private.
./scripts/init-local.ps1
docker compose up -d --build api engine market
./scripts/smoke-acceptance.ps1
./scripts/demo.ps1
```

Initialization creates the database/tables only if absent and adds missing columns; it never drops data. Re-running it is safe. The demo requires an empty BETA book and leaves it empty on success. Existing synthetic ALFA liquidity is independent.

Local ports (loopback only): API 51880; Market Data 51881; SQL 15433; AMQP 15672; RabbitMQ management 15673; Redis 16379. Credentials are loaded from ignored `.env`. Never publish that file. SQL/RabbitMQ volumes persist across `docker compose down`.

```powershell
docker compose stop     # conserve local resources; preserve data
# docker compose down  # remove project containers/network; preserve named volumes
```

No cloud provisioning is needed. GitHub infrastructure CI is manually triggered; local verification is the default.

## API

OpenAPI: http://localhost:51880/openapi/v1.json and http://localhost:51881/openapi/v1.json.

| Method/path | Service | Meaning |
|---|---|---|
| POST /orders | API | Accept limit or market command; requires Idempotency-Key |
| POST /orders/{id}/cancel | API | Accept cancellation; requires Idempotency-Key |
| GET /commands/{id} | API | Accepted/Processed and outcome |
| GET /orders/{id} | API | Committed order state; pending IDs may return 404 |
| GET /executions | API | Committed executions; identity = commandId plus index |
| GET /books/{ALFA or BETA} | Market | Versioned aggregated bids/asks |
| GET /events | Market | SSE full market snapshots including trades |
| GET /health, /ready | All | Liveness and SQL schema/halt readiness; Market also checks Redis |

Order JSON: `{"symbol":"ALFA","side":0,"kind":0,"quantity":10,"price":12.50}`. Side 0=buy/1=sell; kind 0=limit/1=market. Market price must be null. Status 0=Open, 1=PartiallyFilled, 2=Filled, 3=Cancelled. Prices support two decimal places. Quantities are positive integers.

```powershell
$headers = @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
Invoke-RestMethod http://localhost:51880/orders -Method Post -Headers $headers -ContentType application/json -Body '{"symbol":"ALFA","side":1,"kind":0,"quantity":5,"price":20}'
curl.exe -N http://localhost:51881/events
```

HTTP 202 means command and its pending publication are committed in SQL. It does not mean active, filled, or cancelled. Poll /commands until Processed, then query order/executions. A limit remainder becomes active only in the committed engine state. A repeated key with the same normalized payload returns the original ID; conflicting reuse returns 409. Cancellation outcomes: Cancelled, Filled, or Unknown. Repeated cancellation is safe.

## Verification

```powershell
dotnet restore
dotnet build --no-restore
dotnet test --no-restore --filter 'Category!=Infrastructure'
./scripts/test-infrastructure.ps1
./scripts/demo.ps1
```

Infrastructure tests use actual SQL, RabbitMQ, Redis and HTTP in the Compose network. Without RUN_INFRA_TESTS=1 they explicitly skip; host unit tests are not called end-to-end tests. The isolated runner creates a random Compose project with no published ports and removes only its own test volumes afterward. `./scripts/smoke-outbox-recovery.ps1` checks acceptance during an actual RabbitMQ outage and eventual processing after restart. The demo verifies FIFO, partial fills, cancellation, market IOC remainder, duplicate acceptance, engine restart replay, and Redis projection restart.

Executed checks are recorded in [verification evidence](docs/verification.md). See [matching rules](docs/matching-rules.md), [reliability](docs/reliability.md), [design decisions](docs/design-decisions.md), [interview guide](docs/interview-guide.md), and [resume evidence](docs/resume-claims.md).

## Limits and troubleshooting

This is a small simulator: one global SQL lock serializes all symbols and replicas. Full-history replay per wakeup favors simplicity over throughput. Durable order state is a JSON document in SQL; executions also have a normalized table with a unique (CommandId, FillIndex) key. SSE sends full-state updates and is not a resumable event log. There is no authentication, order ownership, risk engine, market session calendar, or real exchange connectivity. No performance claims have been measured.

If a port is occupied, change only the host side in compose.yaml and script URLs. If /ready returns 503, initialize schema and inspect `docker compose logs engine market`. Five consecutive matching failures halt all symbols and park a message in commands.dead: inspect the durable command log, repair the cause, then explicitly clear PipelineFailure after review. Never skip a failed command silently. Redis can be rebuilt by restarting market; do not clear durable SQL/RabbitMQ volumes unless deliberately resetting a disposable environment.
