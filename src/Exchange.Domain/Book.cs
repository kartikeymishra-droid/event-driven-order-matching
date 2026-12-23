namespace Exchange.Domain;

/// <summary>
/// Order book for one symbol with price-time priority: best price first, then oldest first.
/// Not thread-safe; the engine is the single writer.
/// </summary>
public sealed class Book(string symbol)
{
    public static readonly IReadOnlyList<string> Symbols = ["ALFA", "BETA"];

    // Best price first on both sides. Each level is a FIFO queue.
    private readonly SortedDictionary<decimal, LinkedList<Order>> bids =
        new(Comparer<decimal>.Create((a, b) => b.CompareTo(a)));
    private readonly SortedDictionary<decimal, LinkedList<Order>> asks = [];
    private readonly Dictionary<Guid, Order> orders = [];
    // Direct access to a resting order's place in its queue makes cancelling O(1) within the level.
    private readonly Dictionary<Guid, LinkedListNode<Order>> resting = [];
    private long lastSequence;

    /// <summary>Every order ever submitted, including filled and cancelled ones.</summary>
    public IReadOnlyCollection<Order> Orders => orders.Values;

    public static void Validate(Order order)
    {
        var validPrice = order.Kind switch
        {
            Kind.Limit => order.Price > 0 && decimal.Round(order.Price.Value, 2) == order.Price,
            Kind.Market => order.Price is null,
            _ => false
        };
        if (!validPrice || order.Quantity <= 0 || !Enum.IsDefined(order.Side) || !Symbols.Contains(order.Symbol))
            throw new ArgumentException("Invalid order");
    }

    /// <summary>Matches the order, then rests a limit remainder or cancels a market remainder.</summary>
    public IReadOnlyList<Fill> Submit(Order order)
    {
        Validate(order);
        if (order.Symbol != symbol || order.Sequence <= lastSequence || orders.ContainsKey(order.Id))
            throw new InvalidOperationException("Duplicate or out-of-order submission");
        lastSequence = order.Sequence;
        orders.Add(order.Id, order);

        var fills = Match(order);
        if (order.Remaining == 0) order.Status = Status.Filled;
        else if (order.Kind == Kind.Market) order.Status = Status.Cancelled;
        else Rest(order);
        return fills;
    }

    /// <summary>Returns "Cancelled", "Filled" if it already completed, or "Unknown". Safe to repeat.</summary>
    public string Cancel(Guid id)
    {
        if (!orders.TryGetValue(id, out var order)) return "Unknown";
        if (!resting.Remove(id, out var node)) return order.Status.ToString();
        var side = order.Side == Side.Buy ? bids : asks;
        var queue = node.List!;
        queue.Remove(node);
        if (queue.Count == 0) side.Remove(order.Price!.Value);
        order.Status = Status.Cancelled;
        return "Cancelled";
    }

    private List<Fill> Match(Order taker)
    {
        var fills = new List<Fill>();
        var opposite = taker.Side == Side.Buy ? asks : bids;
        while (taker.Remaining > 0 && opposite.Count > 0)
        {
            var (price, queue) = opposite.First();
            if (!Accepts(taker, price)) break;
            var maker = queue.First!.Value;
            var quantity = Math.Min(taker.Remaining, maker.Remaining);
            fills.Add(new(maker.Id, taker.Id, quantity, price));
            taker.Remaining -= quantity;
            maker.Remaining -= quantity;
            maker.Status = maker.Remaining == 0 ? Status.Filled : Status.PartiallyFilled;
            if (maker.Remaining > 0) continue;
            queue.RemoveFirst();
            resting.Remove(maker.Id);
            if (queue.Count == 0) opposite.Remove(price);
        }
        return fills;
    }

    private static bool Accepts(Order taker, decimal price) =>
        taker.Kind == Kind.Market || (taker.Side == Side.Buy ? price <= taker.Price : price >= taker.Price);

    private void Rest(Order order)
    {
        order.Status = order.Remaining < order.Quantity ? Status.PartiallyFilled : Status.Open;
        var side = order.Side == Side.Buy ? bids : asks;
        if (!side.TryGetValue(order.Price!.Value, out var queue)) side.Add(order.Price.Value, queue = []);
        resting.Add(order.Id, queue.AddLast(order));
    }
}
