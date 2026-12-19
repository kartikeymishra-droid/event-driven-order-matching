namespace Exchange.Domain;

public enum Side { Buy, Sell }
public enum Kind { Limit, Market }
public enum Status { Open, PartiallyFilled, Filled, Cancelled }
public sealed record Order(Guid Id, string Symbol, Side Side, Kind Kind, int Quantity, decimal? Price, long Sequence)
{
    [System.Text.Json.Serialization.JsonInclude]
    public int Remaining { get; internal set; } = Quantity;
    [System.Text.Json.Serialization.JsonInclude]
    public Status Status { get; internal set; } = Status.Open;
}
public sealed record Fill(Guid Maker, Guid Taker, int Quantity, decimal Price);
public sealed class Book(string symbol)
{
    private readonly SortedDictionary<decimal, LinkedList<Order>> bids = new(Comparer<decimal>.Create((a, b) => b.CompareTo(a)));
    private readonly SortedDictionary<decimal, LinkedList<Order>> asks = new();
    private readonly Dictionary<Guid, Order> orders = new();
    private readonly Dictionary<Guid, LinkedListNode<Order>> nodes = new();
    private long sequence;
    public IReadOnlyCollection<Order> Orders => orders.Values;
    public static void Validate(Order o)
    {
        if (o.Symbol is not ("ALFA" or "BETA") || o.Quantity <= 0 || !Enum.IsDefined(o.Side) || !Enum.IsDefined(o.Kind)
            || (o.Kind == Kind.Limit && (o.Price is null or <= 0 || decimal.Round(o.Price.Value, 2) != o.Price))
            || (o.Kind == Kind.Market && o.Price != null)) throw new ArgumentException("Invalid order");
    }
    public IReadOnlyList<Fill> Submit(Order o)
    {
        Validate(o);
        if (o.Symbol != symbol || o.Sequence <= sequence || orders.ContainsKey(o.Id)) throw new InvalidOperationException("Duplicate or out-of-order submission");
        sequence = o.Sequence;
        orders.Add(o.Id, o);
        var fills = new List<Fill>();
        var opposite = o.Side == Side.Buy ? asks : bids;
        while (o.Remaining > 0 && opposite.Count > 0)
        {
            var level = opposite.First();
            if (o.Kind == Kind.Limit && (o.Side == Side.Buy ? level.Key > o.Price : level.Key < o.Price)) break;
            var maker = level.Value.First!.Value;
            int quantity = Math.Min(o.Remaining, maker.Remaining);
            fills.Add(new(maker.Id, o.Id, quantity, level.Key));
            maker.Remaining -= quantity;
            o.Remaining -= quantity;
            maker.Status = maker.Remaining == 0 ? Status.Filled : Status.PartiallyFilled;
            if (maker.Remaining == 0) { level.Value.RemoveFirst(); nodes.Remove(maker.Id); }
            if (level.Value.Count == 0) opposite.Remove(level.Key);
        }
        o.Status = o.Remaining == 0 ? Status.Filled : o.Kind == Kind.Market ? Status.Cancelled : o.Remaining < o.Quantity ? Status.PartiallyFilled : Status.Open;
        if (o.Remaining > 0 && o.Kind == Kind.Limit)
        {
            var own = o.Side == Side.Buy ? bids : asks;
            if (!own.TryGetValue(o.Price!.Value, out var queue)) own.Add(o.Price.Value, queue = new());
            nodes.Add(o.Id, queue.AddLast(o));
        }
        return fills;
    }
    public string Cancel(Guid id)
    {
        if (!orders.TryGetValue(id, out var o)) return "Unknown";
        if (!nodes.Remove(id, out var node)) return o.Status.ToString();
        var own = o.Side == Side.Buy ? bids : asks;
        var queue = node.List!;
        queue.Remove(node);
        if (queue.Count == 0) own.Remove(o.Price!.Value);
        o.Status = Status.Cancelled;
        return "Cancelled";
    }
}
