using System.Text.Json.Serialization;

namespace Exchange.Domain;

public enum Side { Buy, Sell }

public enum Kind { Limit, Market }

public enum Status { Open, PartiallyFilled, Filled, Cancelled }

/// <summary>An order and its progress. Only the book changes Remaining and Status.</summary>
public sealed record Order(Guid Id, string Symbol, Side Side, Kind Kind, int Quantity, decimal? Price, long Sequence)
{
    [JsonInclude]
    public int Remaining { get; internal set; } = Quantity;

    [JsonInclude]
    public Status Status { get; internal set; } = Status.Open;

    /// <summary>True while the order waits in the book and can still trade.</summary>
    [JsonIgnore]
    public bool IsResting => Status is Status.Open or Status.PartiallyFilled;
}

/// <summary>A trade at the maker's price. The maker was resting; the taker arrived.</summary>
public sealed record Fill(Guid Maker, Guid Taker, int Quantity, decimal Price);
