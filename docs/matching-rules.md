# Matching rules

Domain books support ALFA and BETA. Positive integer quantities; positive limit prices with at most two decimal places. Market orders have no price. Best opposite price first, then FIFO insertion order. Trades execute at resting price. Market remainders cancel. Limit remainders rest. Cancellation preserves executed quantity; repeated cancellation returns Cancelled, filled orders return Filled, unknown IDs return Unknown. The caller must supply strictly increasing sequences and serialize access. The current domain object is not thread-safe.
