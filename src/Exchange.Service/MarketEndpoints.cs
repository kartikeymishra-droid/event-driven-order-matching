using System.Text.Json;
using Exchange.Domain;
using StackExchange.Redis;
using Order = Exchange.Domain.Order;

namespace Exchange.Service;

/// <summary>The market data role's read API, served from the Redis projection.</summary>
public static class MarketEndpoints
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    public static void MapMarketEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/books/{symbol}", GetBookAsync);
        app.MapGet("/events", StreamAsync);
    }

    private static async Task<IResult> GetBookAsync(string symbol, IConnectionMultiplexer redis)
    {
        if (!Book.Symbols.Contains(symbol)) return Results.BadRequest("Unknown symbol");
        string? json = await redis.GetDatabase().StringGetAsync(MarketProjection.SnapshotKey);
        if (json is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var update = JsonSerializer.Deserialize<MarketEvent>(json)!;
        var resting = update.State.Orders.Where(order => order.Symbol == symbol && order.IsResting).ToArray();
        return Results.Ok(new
        {
            symbol,
            update.Version,
            bids = Levels(resting, Side.Buy).OrderByDescending(level => level.Price),
            asks = Levels(resting, Side.Sell).OrderBy(level => level.Price)
        });
    }

    private sealed record Level(decimal? Price, long Quantity);

    private static IEnumerable<Level> Levels(IEnumerable<Order> orders, Side side) => orders
        .Where(order => order.Side == side)
        .GroupBy(order => order.Price)
        .Select(level => new Level(level.Key, level.Sum(order => (long)order.Remaining)));

    /// <summary>Server-sent events: the full state, again whenever it changes.</summary>
    private static async Task StreamAsync(HttpContext context, IConnectionMultiplexer redis)
    {
        var token = context.RequestAborted;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        string? last = null;
        while (!token.IsCancellationRequested)
        {
            string? json = await redis.GetDatabase().StringGetAsync(MarketProjection.SnapshotKey);
            if (json is not null && json != last)
            {
                last = json;
                await context.Response.WriteAsync($"event: market\ndata: {json}\n\n", token);
                await context.Response.Body.FlushAsync(token);
            }
            await Task.Delay(PollInterval, token);
        }
    }
}
