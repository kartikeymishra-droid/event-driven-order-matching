# Event-Driven Order Matching

[![build](https://github.com/kartikeymishra-droid/event-driven-order-matching/actions/workflows/build.yml/badge.svg)](https://github.com/kartikeymishra-droid/event-driven-order-matching/actions/workflows/build.yml)

A simulated exchange in C#/.NET 10. Orders arrive over REST, match by price and time, and appear in a live market data feed. It is built to give the same result when messages repeat, services restart, or RabbitMQ and Redis go down.

**Stack:** C# · .NET 10 · SQL Server · RabbitMQ · Redis · Docker Compose · xUnit · NSubstitute

| Focus | How |
|---|---|
| Matching | Sorted price levels with FIFO queues; limit and market orders, partial fills, cancellation |
| No lost orders | The order and its outbox entry commit in one SQL transaction before the client gets an answer |
| No double fills | Idempotency keys, a SQL-assigned sequence, and deterministic replay of the command log |
| Failure handling | Broker confirms, a durable halt after five failed attempts, and a Redis projection rebuilt from SQL |
| Evidence | 31 test cases, six of them on real SQL Server, RabbitMQ and Redis, and a scripted demo, all in CI |

**Read next:** [Code walkthrough](docs/walkthrough.md) · [Reliability](docs/reliability.md) · [Design decisions](docs/design-decisions.md) · [Verification](docs/verification.md) · [Matching rules](docs/matching-rules.md)

## How it works

```mermaid
flowchart LR
  Client -->|orders| API[Order API]
  API -->|command + outbox| SQL[(SQL Server)]
  SQL <-->|replay, commit results| Engine[Matching engine]
  Engine <-->|wakeups| Rabbit[RabbitMQ]
  Rabbit -->|market events| Market[Market Data]
  SQL -. rebuild on start .-> Market
  Market --> Redis[(Redis)]
  Market -->|books, live events| Client
```

The three services run from one image with different roles. The matching library, `Exchange.Domain`, has no infrastructure dependencies.

## Run locally

You need Docker with Linux containers and PowerShell.

```powershell
Copy-Item .env.example .env    # then replace both placeholder passwords
./scripts/init-local.ps1       # starts SQL Server, RabbitMQ and Redis, creates the schema
docker compose up -d --build api engine market
./scripts/demo.ps1             # checks matching, restarts and recovery
```

The demo needs an empty BETA book and leaves it empty. All ports are bound to 127.0.0.1: API 5280, Market Data 5281, SQL Server 15433, RabbitMQ 15672 (management UI 15673), Redis 16379.

`docker compose down` removes the containers and keeps the data. Add `-v` to delete the data too.

## API

OpenAPI documents: `http://localhost:5280/openapi/v1.json` and `http://localhost:5281/openapi/v1.json`.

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
Invoke-RestMethod http://localhost:5280/orders -Method Post -Headers $headers -ContentType application/json -Body '{"symbol":"ALFA","side":1,"kind":0,"quantity":5,"price":20}'
curl.exe -N http://localhost:5281/events
```

HTTP 202 means command and its pending publication are committed in SQL. It does not mean active, filled, or cancelled. Poll /commands until Processed, then query order/executions. A limit remainder becomes active only in the committed engine state. A repeated key with the same normalized payload returns the original ID; conflicting reuse returns 409. Cancellation outcomes: Cancelled, Filled, or Unknown. Repeated cancellation is safe.

## Test

```powershell
dotnet test                        # unit tests; integration tests are skipped
./scripts/test-infrastructure.ps1  # everything, in a separate Compose project that is removed afterwards
./scripts/smoke-outbox-recovery.ps1  # stops RabbitMQ, places an order, checks that it is processed later
```

## Limits

- One lock serializes all symbols, and each batch replays the full history. This keeps recovery simple and limits throughput.
- Two fictional symbols, ALFA and BETA. No accounts, authentication, risk checks or real market connection.
- The event stream sends full state and cannot resume from an earlier event.

## Troubleshooting

- **`/ready` returns 503:** run `init-local.ps1`, then check `docker compose logs engine market`.
- **Matching has halted:** a command failed five times. Find it in the engine log, fix the cause, then delete the row in `PipelineFailure`. Do not skip the command silently, because later results depend on it.
- **Port in use:** change the host side in `compose.yaml` and pass the new address to the scripts.
