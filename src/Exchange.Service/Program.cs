using Exchange.Service;
using StackExchange.Redis;

// One image, three roles: the order API (default), the matching engine, and market data.
var builder = WebApplication.CreateBuilder(args);
var role = builder.Configuration["Role"];

builder.Services.AddOpenApi();
builder.Services.AddSingleton<ExchangeDatabase>();
if (role == "engine") builder.Services.AddHostedService<Pipeline>();
if (role == "market")
{
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    {
        var options = ConfigurationOptions.Parse(builder.Configuration["Redis"] ?? "redis:6379");
        options.AbortOnConnectFail = false; // start without Redis and keep trying
        return ConnectionMultiplexer.Connect(options);
    });
    builder.Services.AddHostedService<MarketProjection>();
}

var app = builder.Build();
app.Services.GetRequiredService<ExchangeDatabase>(); // fail at startup if it is not configured
app.MapOpenApi();
app.MapGet("/health", () => Results.Ok(new { status = "alive" }));
app.MapGet("/ready", async (ExchangeDatabase database, IServiceProvider services, ILogger<Program> log, CancellationToken token) =>
{
    try
    {
        var ready = await database.IsReadyAsync(token);
        if (services.GetService<IConnectionMultiplexer>() is { } redis) await redis.GetDatabase().PingAsync();
        return Results.StatusCode(ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception e) when (!token.IsCancellationRequested)
    {
        log.LogWarning("Not ready: {Reason}", e.Message);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
if (role == "market") app.MapMarketEndpoints();
else if (role != "engine") app.MapOrderEndpoints();
app.Run();
