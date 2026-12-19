# Design decisions

.NET 10 is the installed supported LTS. One deployable image exposes three role-specific processes to keep packaging small; only API maps acceptance/status/history routes, only Market maps book/SSE routes, and Engine owns matching/outbox relay. The shared domain is infrastructure-free.

SortedDictionary price levels and linked FIFO queues make price priority explicit and cancellation efficient. SQL is authoritative; RabbitMQ carries durable wakeups and market events; Redis is a rebuildable projection.

A global SQL application lock is stronger than per-symbol serialization. It avoids sequence commit inversion and fences replicas without a distributed lease service. Full replay per wakeup handles uncertain commits simply. These are conscious portfolio-scale tradeoffs, not high-throughput exchange design. Normalize results, add per-symbol partitioning and checkpoints only with tests preserving existing semantics.

SSE sends full book/trade state; it is easy to inspect with curl and reconnect. It has no resumable event history. The market projection uses fixed-width version strings to avoid floating-point loss in Lua bigint comparisons.

Infrastructure CI is manually triggered, with local Docker tests as the normal verification path. Secrets are generated locally or in ephemeral CI environment files and never committed. No paid cloud services are required.
