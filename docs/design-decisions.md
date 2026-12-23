# Design decisions

| Decision | Why | Cost |
|---|---|---|
| SQL Server is the only authority. RabbitMQ carries wakeups, Redis is a projection | Losing or repeating a message, or losing Redis, cannot change a result | Every command waits for a SQL commit |
| Outbox columns instead of publishing during the request | Orders are accepted while RabbitMQ is down | A short relay delay |
| One lock for sequencing and matching | Sequences become visible in order, and only one engine can write | All symbols are serialized |
| Replay the whole log for each batch | After an uncertain commit there is no wrong state in memory to repair | Work grows with history |
| Halt on a poison command | No later order can jump the queue | Everything waits for an operator |
| One image with three roles | One build and one version to deploy | Roles share dependencies |
| Full state in every market event | Any single event repairs the projection | Events grow with history |

One replay handles every accepted command. The remaining wakeups of a burst find nothing unprocessed and are acknowledged without a replay.

**To scale it:** one lock and one engine per symbol, checkpoints so that replay starts from a snapshot, orders in rows instead of one JSON document, and book deltas instead of full state. Each step must keep a single writer per book.
