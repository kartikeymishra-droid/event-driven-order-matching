# Matching rules

Domain books support ALFA and BETA. Positive integer quantities; positive limit prices with at most two decimal places. Market orders have no price. Best opposite price first, then FIFO insertion order. Trades execute at resting price. Market remainders cancel. Limit remainders rest. Cancellation preserves executed quantity; repeated cancellation returns Cancelled, filled orders return Filled, unknown IDs return Unknown. The caller must supply strictly increasing sequences and serialize access. The current domain object is not thread-safe.

## State transitions

Before engine commit, only the command is Accepted. After processing: an untouched limit remainder is Open; a filled portion with a resting remainder is PartiallyFilled; zero remaining is Filled; a market with any unfilled remainder is Cancelled. Cancelling Open/PartiallyFilled removes only the remainder and sets Cancelled. Filled/Cancelled are terminal. The remaining field on Cancelled records unexecuted quantity; it is not resting liquidity. Executed quantity is Quantity minus Remaining. All book mutation is serialized by the engine; Submit rejects duplicate IDs and non-increasing server sequences. Cancellation outcomes are recorded against their command IDs.
