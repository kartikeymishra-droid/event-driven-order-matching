# Resume claim evidence

| Claim | Evidence | Limitation |
|---|---|---|
| C#/.NET REST microservices | Exchange.Service acceptance endpoint | One service; cancel and execution APIs missing |
| RabbitMQ and matching | Exchange.Domain/Book.cs, MatchingTests.cs | RabbitMQ client dependency only; no transport integration |
| SQL fills and Redis snapshots | SQL command acceptance schema | Fills and Redis projection missing |
| xUnit, NSubstitute, Compose | xUnit matching tests | NSubstitute unused; Compose missing |

Seven tests passed and initial build succeeded. No infrastructure/end-to-end verification has run. This repository does not yet substantiate the original complete resume claims.
