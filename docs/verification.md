# Local verification evidence

Executed on Windows with Docker Desktop Linux containers and .NET SDK 10.0.405.

- Solution build: zero warnings, zero errors.
- Unit suite: 13 passed (domain semantics, seeded 1,000-order invariants, NSubstitute outbox failure/retry boundary).
- Isolated Docker suite: 16 passed, zero skipped; actual SQL Server, RabbitMQ, Redis, API and Market Data. Covers SQL processing, duplicate HTTP/message delivery, concurrency ordered by SQL sequence, Redis stale update rejection, SSE, five-attempt poison halt and dead-letter handling.
- scripts/smoke-outbox-recovery.ps1: passed acceptance while RabbitMQ was stopped, followed by eventual processing after restart.
- scripts/demo.ps1: passed FIFO/partial fills/cancel/market IOC/idempotency/engine restart and Redis projection deletion/rebuild.
- Disposable test runner removed only its random test project's containers/volumes. Demo data was retained.

GitHub infrastructure workflow is defined but was not dispatched. No benchmark or exhaustive transaction-commit uncertainty fault injection has been executed. These tests establish simulator behavior, not production-exchange readiness.
