# Verification

GitHub Actions runs everything here except the outage script on every push, on fresh containers.

| Check | Covers |
|---|---|
| 25 unit test cases | Price-time priority, partial fills, cancellation, 1,000 random orders that must conserve quantity, replay determinism, outbox retry after a broker failure |
| 6 integration tests on real SQL Server, RabbitMQ and Redis | Idempotency and conflicts, repeated messages, concurrent orders filled in SQL sequence, stale projection updates, server-sent events, a poison command that halts after five attempts and then recovers |
| `scripts/demo.ps1` | FIFO, partial fills, cancellation, an unfilled market order, engine restart, Redis rebuild |
| `scripts/smoke-outbox-recovery.ps1` | An order accepted while RabbitMQ is stopped is processed after it returns |

## Burst measurement

100 orders submitted at once by 8 clients, three rounds, on one laptop with Docker Desktop. This compares two versions of this code. It is not a throughput benchmark.

| | Before | After |
|---|---|---|
| All orders processed | 1.3–1.8 s | 1.4–1.7 s |
| Command queue empty again | 17–24 s | 3–4 s |

Before, each queued wakeup caused a full replay and one query per historical fill.

## Not covered

Crashes at every point of a commit, network partitions, and sustained load. The tests show how the simulator behaves. They do not show that it is ready for a real exchange.
