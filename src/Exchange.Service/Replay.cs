using System.Text.Json;
using Exchange.Domain;

namespace Exchange.Service;

/// <summary>Rebuilds all state from the command log. Same commands in, same fills out.</summary>
public static class Replay
{
    /// <summary>
    /// Always starts from empty books, so a failed commit cannot leave wrong state in memory.
    /// Throws when a command cannot be read or applied; nothing after it may run.
    /// </summary>
    public static EngineState Run(IEnumerable<DurableCommand> commands)
    {
        var books = Book.Symbols.ToDictionary(symbol => symbol, symbol => new Book(symbol));
        var executions = new List<Execution>();
        var outcomes = new Dictionary<Guid, string>();
        foreach (var command in commands)
        {
            using var document = JsonDocument.Parse(command.Payload);
            if (document.RootElement.TryGetProperty(nameof(CancelRequest.CancelId), out var orderId))
            {
                outcomes[command.Id] = Cancel(books.Values, orderId.GetGuid());
                continue;
            }
            var request = document.Deserialize<OrderRequest>()!;
            var order = new Order(command.Id, request.Symbol, request.Side, request.Kind,
                request.Quantity, request.Price, command.Sequence);
            var fills = books[request.Symbol].Submit(order);
            executions.AddRange(fills.Select((fill, index) => new Execution(command.Id, index, fill)));
            outcomes[command.Id] = "Processed";
        }
        return new(books.Values.SelectMany(book => book.Orders).ToArray(), executions.ToArray(), outcomes);
    }

    // A cancellation names only the order, so every book is asked; at most one knows it.
    private static string Cancel(IEnumerable<Book> books, Guid orderId) =>
        books.Select(book => book.Cancel(orderId)).FirstOrDefault(outcome => outcome != "Unknown") ?? "Unknown";
}
