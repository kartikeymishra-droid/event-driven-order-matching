# Resume claim evidence

| Claim | Evidence | Limitation |
|---|---|---|
| C#/.NET REST microservices | Exchange.Service acceptance endpoint | One service; cancel and execution APIs missing |
| RabbitMQ and matching | Exchange.Domain/Book.cs, MatchingTests.cs | RabbitMQ client dependency only; no transport integration |
| SQL fills and Redis snapshots | SQL command acceptance schema | Fills and Redis projection missing |
| xUnit, NSubstitute, Compose | xUnit matching tests | NSubstitute unused; Compose starts API and dependencies |

Seven tests passed and initial build succeeded. Docker health checks and schema initialization passed. Containerized HTTP acceptance smoke test passed: readiness, SQL persistence, same-key replay, conflicting-key 409, command lookup. Full matching end-to-end verification remains missing. This repository does not yet substantiate the original complete resume claims.

Latest increment: separate engine container now uses RabbitMQ confirmed persistent wakeups and SQL-backed replay results. Local matching smoke passed FIFO/partial fill/cancel; restart replay preserved executions; seven unit tests passed again. Redis projection and complete reliability requirements remain unfinished. See README current increment for limitations.
