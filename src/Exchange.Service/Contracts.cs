using Exchange.Domain;

namespace Exchange.Service;

/// <summary>Body of POST /orders.</summary>
public sealed record OrderRequest(string Symbol, Side Side, Kind Kind, int Quantity, decimal? Price);

/// <summary>Stored payload of a cancellation. The property name tells it apart from an order.</summary>
public sealed record CancelRequest(Guid CancelId);

/// <summary>An accepted command. Sequence is assigned by SQL Server and decides processing order.</summary>
public sealed record DurableCommand(Guid Id, long Sequence, string Payload);

/// <summary>One fill, identified by the command that caused it and its position in that command.</summary>
public sealed record Execution(Guid CommandId, int Index, Fill Fill);

/// <summary>Everything the engine derives from the command log.</summary>
public sealed record EngineState(Order[] Orders, Execution[] Executions, Dictionary<Guid, string>? Outcomes = null);

/// <summary>Full state after the command with sequence <paramref name="Version"/>.</summary>
public sealed record MarketEvent(long Version, EngineState State);
