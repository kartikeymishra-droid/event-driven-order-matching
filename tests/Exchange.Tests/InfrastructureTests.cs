using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Exchange.Domain;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;
using StackExchange.Redis;
using Order = Exchange.Domain.Order;
namespace Exchange.Tests;

public sealed class InfrastructureFactAttribute : FactAttribute
{
    public InfrastructureFactAttribute() { if (Environment.GetEnvironmentVariable("RUN_INFRA_TESTS") != "1") Skip = "Set RUN_INFRA_TESTS=1 with disposable Compose infrastructure"; }
}
public class InfrastructureTests
{
    [InfrastructureFact]
    [Trait("Category", "Infrastructure")]
    public async Task RealSqlRabbitRedisFlowAndDuplicateDelivery()
    {
        using var http = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("API_URL") ?? "http://api:8080") };
        var key = Guid.NewGuid().ToString(); var request = new OrderRequest("BETA", Side.Buy, Kind.Limit, 3, 1m);
        async Task<Guid> Submit(OrderRequest payload)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = JsonContent.Create(payload) };
            message.Headers.Add("Idempotency-Key", key); using var response = await http.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); return json.RootElement.GetProperty("orderId").GetGuid();
        }
        var id = await Submit(request); Assert.Equal(id, await Submit(request));
        using (var conflict = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = JsonContent.Create(request with { Quantity = 4 }) })
        { conflict.Headers.Add("Idempotency-Key", key); using var response = await http.SendAsync(conflict); Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); }
        Order? order = null;
        for (int i = 0; i < 100; i++) { using var response = await http.GetAsync($"/orders/{id}"); if (response.IsSuccessStatusCode) { order = await response.Content.ReadFromJsonAsync<Order>(); break; } await Task.Delay(100); }
        Assert.NotNull(order); Assert.Equal(3, order.Remaining);
        await using (var sql = new SqlConnection(Environment.GetEnvironmentVariable("ConnectionStrings__Exchange")))
        {
            await sql.OpenAsync(); using var query = new SqlCommand("SELECT COUNT(*) FROM Commands WHERE Id=@id AND Processed=1", sql); query.Parameters.AddWithValue("@id", id); Assert.Equal(1, Convert.ToInt32(await query.ExecuteScalarAsync()));
        }
        var before = await http.GetStringAsync("/executions");
        var factory = new ConnectionFactory { HostName = "rabbit", UserName = "exchange", Password = Environment.GetEnvironmentVariable("RabbitPassword")! };
        await using (var connection = await factory.CreateConnectionAsync())
        await using (var channel = await connection.CreateChannelAsync())
        { await channel.BasicPublishAsync("", "commands", System.Text.Encoding.UTF8.GetBytes(id.ToString())); }
        await Task.Delay(1000); Assert.Equal(before, await http.GetStringAsync("/executions"));
        using var redis = await ConnectionMultiplexer.ConnectAsync("redis:6379"); var db = redis.GetDatabase();
        RedisValue version = RedisValue.Null;
        for (int i = 0; i < 100; i++) { version = await db.StringGetAsync("market:version"); if (!version.IsNull) break; await Task.Delay(100); }
        Assert.False(version.IsNull);
        var snapshot = await db.StringGetAsync("market:snapshot");
        var result = await db.ScriptEvaluateAsync(MarketProjection.UpdateScript, ["market:version", "market:snapshot"], ["00000000000000000000", "stale"]);
        Assert.Equal(0, (int)result); Assert.Equal(snapshot, await db.StringGetAsync("market:snapshot"));
        using (var market = new HttpClient { BaseAddress = new Uri("http://market:8080"), Timeout = TimeSpan.FromSeconds(10) })
        {
            using var snapshotResponse = await market.GetAsync("/books/BETA"); Assert.Equal(HttpStatusCode.OK, snapshotResponse.StatusCode);
            using var live = await market.GetAsync("/events", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal("text/event-stream", live.Content.Headers.ContentType?.MediaType);
            using var stream = new StreamReader(await live.Content.ReadAsStreamAsync());
            Assert.Equal("event: market", await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.StartsWith("data: {", await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        using var cancel = new HttpRequestMessage(HttpMethod.Post, $"/orders/{id}/cancel"); cancel.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()); using var cancelled = await http.SendAsync(cancel); Assert.Equal(HttpStatusCode.Accepted, cancelled.StatusCode);
    }
    [InfrastructureFact]
    [Trait("Category", "Infrastructure")]
    public async Task ConcurrentSubmissionsMatchAuthoritativeSequence()
    {
        using var http = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("API_URL") ?? "http://api:8080") };
        async Task<Guid> Place(OrderRequest request)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = JsonContent.Create(request) };
            message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()); using var response = await http.SendAsync(message); Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); return json.RootElement.GetProperty("orderId").GetGuid();
        }
        async Task Wait(Guid id)
        {
            for (int i = 0; i < 200; i++) { using var json = JsonDocument.Parse(await http.GetStringAsync($"/commands/{id}")); if (json.RootElement.GetProperty("status").GetString() == "Processed") return; await Task.Delay(100); }
            Assert.Fail("Processing timeout");
        }
        var ids = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Place(new("BETA", Side.Buy, Kind.Limit, 1, 9999999m))));
        foreach (var id in ids) await Wait(id);
        var expected = new List<Guid>();
        await using (var sql = new SqlConnection(Environment.GetEnvironmentVariable("ConnectionStrings__Exchange")))
        {
            await sql.OpenAsync(); using var query = new SqlCommand("SELECT Id FROM Commands ORDER BY Sequence", sql); using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) if (ids.Contains(reader.GetGuid(0))) expected.Add(reader.GetGuid(0));
        }
        var taker = await Place(new("BETA", Side.Sell, Kind.Market, 10, null)); await Wait(taker);
        using var executions = JsonDocument.Parse(await http.GetStringAsync("/executions"));
        var actual = executions.RootElement.EnumerateArray().Where(e => e.GetProperty("fill").GetProperty("taker").GetGuid() == taker).Select(e => e.GetProperty("fill").GetProperty("maker").GetGuid()).ToArray();
        Assert.Equal(expected, actual);
    }
    [DisposableFact]
    [Trait("Category", "Infrastructure")]
    public async Task PoisonCommandIsBoundedAndHaltsLaterCommands()
    {
        var bad = Guid.NewGuid(); var later = Guid.NewGuid();
        await using var sql = new SqlConnection(Environment.GetEnvironmentVariable("ConnectionStrings__Exchange")); await sql.OpenAsync();
        try
        {
            using (var inject = new SqlCommand("INSERT Commands(Id,ClientKey,Payload) VALUES(@bad,@badkey,'invalid-json'),(@later,@laterkey,@payload)", sql))
            {
                inject.Parameters.AddWithValue("@bad", bad); inject.Parameters.AddWithValue("@later", later); inject.Parameters.AddWithValue("@badkey", bad.ToString()); inject.Parameters.AddWithValue("@laterkey", later.ToString()); inject.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(new OrderRequest("BETA", Side.Buy, Kind.Market, 1, null))); await inject.ExecuteNonQueryAsync();
            }
            var halted = false;
            for (int i = 0; i < 200; i++) { using var query = new SqlCommand("SELECT Halted FROM PipelineFailure WHERE Id=1", sql); if (await query.ExecuteScalarAsync() is true) { halted = true; break; } await Task.Delay(100); }
            Assert.True(halted);
            using (var query = new SqlCommand("SELECT Attempts FROM PipelineFailure WHERE Id=1", sql)) Assert.Equal(5, Convert.ToInt32(await query.ExecuteScalarAsync()));
            using (var query = new SqlCommand("SELECT Processed FROM Commands WHERE Id=@id", sql)) { query.Parameters.AddWithValue("@id", later); Assert.Equal(false, await query.ExecuteScalarAsync()); }
            var factory = new ConnectionFactory { HostName = "rabbit", UserName = "exchange", Password = Environment.GetEnvironmentVariable("RabbitPassword")! };
            await using var connection = await factory.CreateConnectionAsync(); await using var channel = await connection.CreateChannelAsync();
            BasicGetResult? dead = null;
            for (int i = 0; i < 100; i++) { dead = await channel.BasicGetAsync("commands.dead", true); if (dead is not null) break; await Task.Delay(100); }
            Assert.NotNull(dead);
        }
        finally
        {
            // Artificial poison input is removed only inside a disposable isolated test database.
            using var repair = new SqlCommand("DELETE Commands WHERE Id=@id; DELETE PipelineFailure", sql); repair.Parameters.AddWithValue("@id", bad); await repair.ExecuteNonQueryAsync();
        }
    }
}
public sealed class DisposableFactAttribute : FactAttribute
{
    public DisposableFactAttribute() { if (Environment.GetEnvironmentVariable("DISPOSABLE_TESTS") != "1") Skip = "Fault injection requires the isolated test runner"; }
}
