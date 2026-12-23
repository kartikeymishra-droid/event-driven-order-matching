# Code walkthrough

A reading order that follows one order through the system.

1. **Accept** ([OrderEndpoints.cs](../src/Exchange.Service/OrderEndpoints.cs), [ExchangeDatabase.cs](../src/Exchange.Service/ExchangeDatabase.cs)). `POST /orders` validates the order, then `AcceptAsync` takes the sequencing lock, compares the client key and payload, and inserts the command. The answer is 202: stored, not yet matched.
2. **Relay** ([Pipeline.cs](../src/Exchange.Service/Pipeline.cs), [Messaging.cs](../src/Exchange.Service/Messaging.cs)). The engine publishes unpublished rows with broker confirms and marks them afterwards. A crash in between publishes twice, never zero times.
3. **Match** ([Replay.cs](../src/Exchange.Service/Replay.cs), [Book.cs](../src/Exchange.Domain/Book.cs)). Each message is only a wakeup. The engine replays the SQL command log in sequence order into empty books.
4. **Commit** ([EngineStore.cs](../src/Exchange.Service/EngineStore.cs)). State, processed flags, new executions and the market event are saved in one transaction. Only then is the message acknowledged.
5. **Project** ([MarketProjection.cs](../src/Exchange.Service/MarketProjection.cs), [MarketEndpoints.cs](../src/Exchange.Service/MarketEndpoints.cs)). Market Data writes the newest version to Redis with a compare-and-set script and serves books and server-sent events from it.

## The book

Each side is a `SortedDictionary` of price levels, best price first, and each level is a `LinkedList` in arrival order. With *P* price levels:

| Operation | Cost |
|---|---|
| Find the best level | O(log P) |
| Fill one maker | O(1), plus O(log P) when its level empties |
| Add a resting order | O(log P) |
| Cancel | O(1) through a stored list node, plus O(log P) when its level empties |

Replaying the whole log and rewriting the JSON state costs far more than this as history grows. That is the first thing to change for throughput; see [design decisions](design-decisions.md).
