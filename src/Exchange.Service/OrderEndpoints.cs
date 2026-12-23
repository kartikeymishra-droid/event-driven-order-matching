using System.Globalization;
using System.Text.Json;
using Exchange.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Exchange.Service;

/// <summary>The order API role: accepts commands and reports what the engine has committed.</summary>
public static class OrderEndpoints
{
    private const string KeyRequired = "Idempotency-Key (1–128 characters) required";

    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/orders", PlaceAsync);
        app.MapPost("/orders/{id:guid}/cancel", CancelAsync);
        app.MapGet("/commands/{id:guid}", GetCommandAsync);
        app.MapGet("/orders/{id:guid}", GetOrderAsync);
        app.MapGet("/executions", GetExecutionsAsync);
    }

    private static async Task<IResult> PlaceAsync(OrderRequest request, HttpContext context,
        ExchangeDatabase database, ILogger<OrderRequest> log,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (!IsValidKey(idempotencyKey)) return Results.BadRequest(KeyRequired);
        try
        {
            Book.Validate(new(Guid.Empty, request.Symbol, request.Side, request.Kind, request.Quantity, request.Price, 1));
        }
        catch (ArgumentException e)
        {
            return Results.BadRequest(e.Message);
        }
        var payload = JsonSerializer.Serialize(request with { Price = WithoutTrailingZeros(request.Price) });
        var (id, conflicts) = await database.AcceptAsync(idempotencyKey!, payload);
        if (conflicts) return Results.Conflict("Key reused with different payload");
        log.LogInformation("Accepted order {OrderId}, trace {TraceId}", id, context.TraceIdentifier);
        return Results.Accepted($"/commands/{id}", new { commandId = id, orderId = id });
    }

    private static async Task<IResult> CancelAsync(Guid id, ExchangeDatabase database,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (!IsValidKey(idempotencyKey)) return Results.BadRequest(KeyRequired);
        var payload = JsonSerializer.Serialize(new CancelRequest(id));
        var (commandId, conflicts) = await database.AcceptAsync(idempotencyKey!, payload);
        return conflicts
            ? Results.Conflict("Key reused with different payload")
            : Results.Accepted($"/commands/{commandId}", new { commandId });
    }

    private static async Task<IResult> GetCommandAsync(Guid id, ExchangeDatabase database, CancellationToken token)
    {
        if (await database.FindCommandAsync(id, token) is not { } command) return Results.NotFound();
        var state = command.Processed ? await database.ReadStateAsync(token) : null;
        return Results.Ok(new
        {
            commandId = id,
            status = command.Processed ? "Processed" : "Accepted",
            outcome = state?.State.Outcomes?.GetValueOrDefault(id),
            payload = command.Payload
        });
    }

    private static async Task<IResult> GetOrderAsync(Guid id, ExchangeDatabase database, CancellationToken token)
    {
        var state = await database.ReadStateAsync(token);
        var order = state?.State.Orders.SingleOrDefault(order => order.Id == id);
        return order is null ? Results.NotFound() : Results.Ok(order);
    }

    private static async Task<Execution[]> GetExecutionsAsync(ExchangeDatabase database, CancellationToken token) =>
        (await database.ReadStateAsync(token))?.State.Executions ?? [];

    private static bool IsValidKey(string? key) => !string.IsNullOrWhiteSpace(key) && key.Length <= 128;

    // 12.5 and 12.50 are the same price, so a retry may use either without causing a conflict.
    private static decimal? WithoutTrailingZeros(decimal? price) => price is null ? null
        : decimal.Parse(price.Value.ToString("G29", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
