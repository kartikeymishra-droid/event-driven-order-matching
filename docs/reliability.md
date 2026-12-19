# Reliability status

Only command acceptance is durable today. SQL serializable range locks protect client-key lookup and insertion. Identical serialized requests return the original ID; conflicting payloads return 409. A committed insert is accepted, but there is no active-order transition yet.

Before connecting a worker: add atomic command/outbox writes, per-symbol sequence allocation, durable consumer deduplication, atomic result/outbox transactions, and replay recovery after every uncertain commit. Preserve sequence across retries; poison commands must halt their symbol until explicitly resolved. Redis must be disposable and reject stale versions. Do not claim exactly-once transport delivery.

## Implemented processing increment

Pending Commands.Published rows now function as a transactional outbox. Pipeline publishes persistent wakeups with confirms and marks publication afterward. Acceptance and processing share a SQL application lock, establishing a global committed order. Processing replays all commands into fresh books and atomically replaces durable results with processing flags before ack. Duplicate transport delivery recomputes results deterministically. Recovery currently runs on the next wakeup. Tests against local Docker passed FIFO, partial fill, cancellation, acceptance idempotency, and restart replay. Bounded poison retries and DLQ are still missing; a poison command blocks subsequent global progress. This supersedes the earlier acceptance-only status above.
