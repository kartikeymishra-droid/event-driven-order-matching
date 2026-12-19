using System.Text.Json;
using Exchange.Domain;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["Role"] == "engine") builder.Services.AddHostedService<Pipeline>();
if (builder.Configuration["Role"] == "market") builder.Services.AddHostedService<MarketProjection>();
builder.Services.AddOpenApi();
var app = builder.Build();
app.MapOpenApi();
var connection = builder.Configuration.GetConnectionString("Exchange") ?? throw new InvalidOperationException("ConnectionStrings__Exchange is required");
async Task<SqlConnection> Open() { var c = new SqlConnection(connection); await c.OpenAsync(); return c; }
app.MapGet("/health", () => Results.Ok(new { status = "alive" }));
app.MapGet("/ready", async () =>
{
    try
    {
        await using var c = await Open();
        using var query = new SqlCommand("SELECT CASE WHEN OBJECT_ID('EngineState') IS NULL OR OBJECT_ID('MarketOutbox') IS NULL THEN 0 ELSE 1 END", c);
        if (Convert.ToInt32(await query.ExecuteScalarAsync()) != 1) return Results.StatusCode(503);
        using var halted = new SqlCommand("SELECT Halted FROM PipelineFailure WHERE Id=1", c);
        if (await halted.ExecuteScalarAsync() is true) return Results.StatusCode(503);
        if (builder.Configuration["Role"] == "market") { using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(builder.Configuration["Redis"] ?? "redis:6379"); await redis.GetDatabase().PingAsync(); }
        return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
if (builder.Configuration["Role"] is not ("engine" or "market"))
{
    app.MapPost("/orders", async (OrderRequest request, HttpRequest http, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey) =>
    {
        var key = idempotencyKey ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128) return Results.BadRequest("Idempotency-Key (1–128 characters) required");
        var id = Guid.NewGuid();
        var order = new Order(id, request.Symbol, request.Side, request.Kind, request.Quantity, request.Price, 1);
        try { Book.Validate(order); } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        request = request with { Price = request.Price is decimal price ? decimal.Parse(price.ToString("G29", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture) : null };
        var payload = JsonSerializer.Serialize(request);
        await using var c = await Open();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        using (var sequenceLock = new SqlCommand("DECLARE @r int; EXEC @r=sp_getapplock @Resource='exchange-pipeline',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 51000,'Sequencing lock unavailable',1", c, tx)) await sequenceLock.ExecuteNonQueryAsync();
        using var existing = new SqlCommand("SELECT Id,Payload FROM Commands WITH(UPDLOCK,HOLDLOCK) WHERE ClientKey=@key", c, tx);
        existing.Parameters.AddWithValue("@key", key);
        using (var reader = await existing.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync()) { var oldId = reader.GetGuid(0); var same = reader.GetString(1) == payload; return same ? Results.Accepted($"/commands/{oldId}", new { commandId = oldId, orderId = oldId }) : Results.Conflict("Key reused with different payload"); }
        }
        using var insert = new SqlCommand("INSERT Commands(Id,ClientKey,Payload) VALUES(@id,@key,@payload)", c, tx);
        insert.Parameters.AddWithValue("@id", id); insert.Parameters.AddWithValue("@key", key); insert.Parameters.AddWithValue("@payload", payload);
        await insert.ExecuteNonQueryAsync(); await tx.CommitAsync();
        app.Logger.LogInformation("Accepted command {CommandId} order {OrderId} correlation {CorrelationId}", id, id, http.HttpContext.TraceIdentifier);
        return Results.Accepted($"/commands/{id}", new { commandId = id, orderId = id });
    });
    app.MapGet("/commands/{id:guid}", async (Guid id) =>
    {
        await using var c = await Open();
        using var query = new SqlCommand("SELECT Payload,Processed FROM Commands WHERE Id=@id", c); query.Parameters.AddWithValue("@id", id);
        string payload; bool processed;
        using (var reader = await query.ExecuteReaderAsync()) { if (!await reader.ReadAsync()) return Results.NotFound(); payload = reader.GetString(0); processed = reader.GetBoolean(1); }
        string? outcome = null;
        if (processed) { using var stateQuery = new SqlCommand("SELECT Payload FROM EngineState WHERE Id=1", c); if (await stateQuery.ExecuteScalarAsync() is string json) outcome = JsonSerializer.Deserialize<EngineState>(json)?.Outcomes?.GetValueOrDefault(id); }
        return Results.Ok(new { commandId = id, status = processed ? "Processed" : "Accepted", outcome, payload });
    });
    app.MapGet("/orders/{id:guid}", async (Guid id) =>
    {
        await using var c = await Open(); using var q = new SqlCommand("SELECT Payload FROM EngineState WHERE Id=1", c);
        var payload = await q.ExecuteScalarAsync(); var state = payload is string s ? JsonSerializer.Deserialize<EngineState>(s) : null;
        var order = state?.Orders.SingleOrDefault(o => o.Id == id); return order is null ? Results.NotFound() : Results.Ok(order);
    });
    app.MapGet("/executions", async () =>
    {
        await using var c = await Open(); using var q = new SqlCommand("SELECT Payload FROM EngineState WHERE Id=1", c);
        var payload = await q.ExecuteScalarAsync(); return Results.Ok(payload is string s ? JsonSerializer.Deserialize<EngineState>(s)!.Executions : []);
    });
    app.MapPost("/orders/{id:guid}/cancel", async (Guid id, HttpRequest http, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey) =>
    {
        var key = idempotencyKey ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128) return Results.BadRequest("Idempotency-Key required");
        var payload = JsonSerializer.Serialize(new { CancelId = id }); var commandId = Guid.NewGuid();
        await using var c = await Open(); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        using (var sequenceLock = new SqlCommand("DECLARE @r int; EXEC @r=sp_getapplock @Resource='exchange-pipeline',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 51000,'Sequencing lock unavailable',1", c, tx)) await sequenceLock.ExecuteNonQueryAsync();
        using var check = new SqlCommand("SELECT Id,Payload FROM Commands WITH(UPDLOCK,HOLDLOCK) WHERE ClientKey=@key", c, tx); check.Parameters.AddWithValue("@key", key);
        using (var reader = await check.ExecuteReaderAsync()) if (await reader.ReadAsync()) { var original = reader.GetGuid(0); return reader.GetString(1) == payload ? Results.Accepted($"/commands/{original}", new { commandId = original }) : Results.Conflict(); }
        using var insert = new SqlCommand("INSERT Commands(Id,ClientKey,Payload) VALUES(@id,@key,@payload)", c, tx);
        insert.Parameters.AddWithValue("@id", commandId); insert.Parameters.AddWithValue("@key", key); insert.Parameters.AddWithValue("@payload", payload);
        await insert.ExecuteNonQueryAsync(); await tx.CommitAsync(); return Results.Accepted($"/commands/{commandId}", new { commandId });
    });
}
if (builder.Configuration["Role"] == "market")
{
    app.MapGet("/books/{symbol}", async (string symbol) =>
    {
        if (symbol is not ("ALFA" or "BETA")) return Results.BadRequest("Unknown symbol");
        using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(builder.Configuration["Redis"] ?? "redis:6379");
        var json = await redis.GetDatabase().StringGetAsync("market:snapshot");
        if (json.IsNullOrEmpty) return Results.StatusCode(503);
        var update = JsonSerializer.Deserialize<MarketEvent>((string)json!)!;
        var resting = update.State.Orders.Where(o => o.Symbol == symbol && o.Kind == Kind.Limit && o.Remaining > 0 && o.Status != Status.Cancelled);
        return Results.Ok(new { symbol, update.Version, bids = resting.Where(o => o.Side == Side.Buy).GroupBy(o => o.Price).OrderByDescending(g => g.Key).Select(g => new { price = g.Key, quantity = g.Sum(o => (long)o.Remaining) }), asks = resting.Where(o => o.Side == Side.Sell).GroupBy(o => o.Price).OrderBy(g => g.Key).Select(g => new { price = g.Key, quantity = g.Sum(o => (long)o.Remaining) }) });
    });
    app.MapGet("/events", async (HttpContext context) =>
    {
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(builder.Configuration["Redis"] ?? "redis:6379");
        var db = redis.GetDatabase(); string? last = null;
        while (!context.RequestAborted.IsCancellationRequested)
        {
            var json = await db.StringGetAsync("market:snapshot");
            if (!json.IsNullOrEmpty && (string?)json != last) { last = json; await context.Response.WriteAsync($"event: market\ndata: {last}\n\n", context.RequestAborted); await context.Response.Body.FlushAsync(context.RequestAborted); }
            await Task.Delay(500, context.RequestAborted);
        }
    });
}
app.Run();
public sealed record OrderRequest(string Symbol, Side Side, Kind Kind, int Quantity, decimal? Price);
