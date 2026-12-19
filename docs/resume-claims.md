# Resume claim evidence

| Original claim | Implemented code | Verification |
|---|---|---|
| C#/.NET microservices accepting limit, market, cancel over REST | Program.cs role-specific routes; three Compose processes | Local HTTP demo, acceptance/idempotency and concurrent submission xUnit integration tests |
| RabbitMQ events; price-time engine with sorted levels/FIFO | Pipeline.cs, Book.cs | Domain priority/FIFO tests; real RabbitMQ duplicate delivery; deterministic API demo |
| SQL fills and Redis snapshots | Executions table with unique command/fill key; EngineState; MarketOutbox; MarketProjection.cs | SQL processing record checks; Redis stale-version rejection; actual projection deletion/rebuild demo |
| xUnit, NSubstitute, Docker Compose | Matching/Outbox/Infrastructure tests; compose.yaml and compose.test.yaml | Unit tests; actual disposable SQL/RabbitMQ/Redis; broker boundary failure with NSubstitute |

The project is a portfolio exchange simulator. It uses a global SQL lock and full-history replay, not high-throughput exchange infrastructure. Three roles share one image and service project. There is no real brokerage integration, authentication, or performance benchmark. Poison-command fault injection verifies bounded attempts, a durable halt, and dead-letter delivery. Exhaustive crash/commit-uncertainty injection remains unverified. GitHub infrastructure CI is defined for manual dispatch and has not been executed by the agent; local verification is the evidence above. See README for exact run commands and reliability.md for failure behavior.
