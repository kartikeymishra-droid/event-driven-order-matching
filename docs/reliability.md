# Reliability status

Only command acceptance is durable today. SQL serializable range locks protect client-key lookup and insertion. Identical serialized requests return the original ID; conflicting payloads return 409. A committed insert is accepted, but there is no active-order transition yet.

Before connecting a worker: add atomic command/outbox writes, per-symbol sequence allocation, durable consumer deduplication, atomic result/outbox transactions, and replay recovery after every uncertain commit. Preserve sequence across retries; poison commands must halt their symbol until explicitly resolved. Redis must be disposable and reject stale versions. Do not claim exactly-once transport delivery.
