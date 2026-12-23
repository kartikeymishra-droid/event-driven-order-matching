using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Exchange.Domain;
using Exchange.Service;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;
using StackExchange.Redis;
using Order = Exchange.Domain.Order;

namespace Exchange.Tests;

/// <summary>Runs only inside the Compose network; see scripts/test-infrastructure.ps1.</summary>
public sealed class InfrastructureFactAttribute : FactAttribute
{
    public InfrastructureFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RUN_INFRA_TESTS") != "1")
            Skip = "Set RUN_INFRA_TESTS=1 with disposable Compose infrastructure";
    }
}

/// <summary>For tests that damage shared state and therefore need a database of their own.</summary>
public sealed class DisposableFactAttribute : FactAttribute
{
    public DisposableFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("DISPOSABLE_TESTS") != "1")
            Skip = "Fault injection requires the isolated test runner";
    }
}

[Trait("Category", "Infrastructure")]
public sealed class InfrastructureTests : IDisposable
{
    private readonly HttpClient api = new()
    {
        BaseAddress = new(Environment.GetEnvironmentVariable("API_URL") ?? "http://api:8080")
    };

    public void Dispose() => api.Dispose();

    [InfrastructureFact]
    public async Task RepeatedKeyReturnsTheSameCommandAndConflictsOnOtherPayload()
    {
        var key = Guid.NewGuid().ToString();
        var request = new OrderRequest("BETA", Side.Buy, Kind.Limit, 3, 1m);

        var id = await PlaceAsync(request, key);
        Assert.Equal(id, await PlaceAsync(request, key));

        using var conflict = await PostAsync("/orders", key, request with { Quantity = 4 });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await CancelAsync(id);
    }

    [InfrastructureFact]
    public async Task OrderIsProcessedOnceEvenIfTheMessageArrivesAgain()
    {
        var id = await PlaceAsync(new("BETA", Side.Buy, Kind.Limit, 3, 1m));
        await WaitUntilProcessedAsync(id);
        var order = await api.GetFromJsonAsync<Order>($"/orders/{id}");
        Assert.Equal(3, order!.Remaining);
        var executions = await api.GetStringAsync("/executions");

        await using (var connection = await ConnectRabbitAsync())
        await using (var channel = await connection.CreateChannelAsync())
            await channel.BasicPublishAsync("", Queues.Commands, Encoding.UTF8.GetBytes(id.ToString()));
        await Task.Delay(1000);

        Assert.Equal(executions, await api.GetStringAsync("/executions"));
        await CancelAsync(id);
    }

    [InfrastructureFact]
    public async Task StaleMarketEventDoesNotReplaceNewerSnapshot()
    {
        await WaitUntilProcessedAsync(await PlaceAsync(new("BETA", Side.Buy, Kind.Market, 1, null)));
        using var redis = await ConnectionMultiplexer.ConnectAsync("redis:6379");
        var database = redis.GetDatabase();
        await EventuallyAsync(async () => await database.KeyExistsAsync(MarketProjection.VersionKey), "projection");
        var snapshot = await database.StringGetAsync(MarketProjection.SnapshotKey);

        var applied = await database.ScriptEvaluateAsync(MarketProjection.UpdateScript,
            [MarketProjection.VersionKey, MarketProjection.SnapshotKey], [0.ToString("D20"), "stale"]);

        Assert.Equal(0, (int)applied);
        Assert.NotEqual("stale", (string?)await database.StringGetAsync(MarketProjection.SnapshotKey));
        Assert.False(snapshot.IsNull);
    }

    [InfrastructureFact]
    public async Task MarketDataServesBooksAndStreamsEvents()
    {
        await WaitUntilProcessedAsync(await PlaceAsync(new("BETA", Side.Buy, Kind.Market, 1, null)));
        using var market = new HttpClient { BaseAddress = new("http://market:8080"), Timeout = TimeSpan.FromSeconds(10) };
        await EventuallyAsync(async () =>
        {
            using var book = await market.GetAsync("/books/BETA");
            return book.StatusCode == HttpStatusCode.OK;
        }, "book snapshot");

        using var live = await market.GetAsync("/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", live.Content.Headers.ContentType?.MediaType);
        using var stream = new StreamReader(await live.Content.ReadAsStreamAsync());
        Assert.Equal("event: market", await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.StartsWith("data: {", await stream.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [InfrastructureFact]
    public async Task ConcurrentOrdersFillInSqlSequence()
    {
        // The highest price in the book, so older test orders cannot trade first.
        var ids = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => PlaceAsync(new("BETA", Side.Buy, Kind.Limit, 1, 9_999_999m))));
        foreach (var id in ids) await WaitUntilProcessedAsync(id);
        var taker = await PlaceAsync(new("BETA", Side.Sell, Kind.Market, 10, null));
        await WaitUntilProcessedAsync(taker);

        var expected = new List<Guid>();
        await using (var sql = await ConnectSqlAsync())
        {
            using var query = new SqlCommand("SELECT Id FROM Commands ORDER BY Sequence", sql);
            using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (ids.Contains(reader.GetGuid(0))) expected.Add(reader.GetGuid(0));
        }
        var executions = await api.GetFromJsonAsync<Execution[]>("/executions");
        Assert.Equal(expected, executions!.Where(e => e.Fill.Taker == taker).Select(e => e.Fill.Maker));

        // The SQL table holds the same fills, once each.
        await using var connection = await ConnectSqlAsync();
        Assert.Equal(10, await ScalarAsync(connection, "SELECT COUNT(*) FROM Executions WHERE CommandId=@id", taker));
        Assert.Equal(executions!.Length, await ScalarAsync(connection, "SELECT COUNT(*) FROM Executions"));
    }

    [DisposableFact]
    public async Task PoisonCommandIsRetriedFiveTimesThenHaltsLaterCommands()
    {
        var poison = Guid.NewGuid();
        var later = Guid.NewGuid();
        await using var sql = await ConnectSqlAsync();
        try
        {
            using (var inject = new SqlCommand("""
                INSERT Commands(Id, ClientKey, Payload)
                VALUES(@poison, CONVERT(nvarchar(36), @poison), 'invalid-json'),
                      (@later, CONVERT(nvarchar(36), @later), @payload)
                """, sql))
            {
                inject.Parameters.AddWithValue("@poison", poison);
                inject.Parameters.AddWithValue("@later", later);
                inject.Parameters.AddWithValue("@payload",
                    JsonSerializer.Serialize(new OrderRequest("BETA", Side.Buy, Kind.Market, 1, null)));
                await inject.ExecuteNonQueryAsync();
            }

            await EventuallyAsync(async () =>
                await ScalarAsync(sql, "SELECT Halted FROM PipelineFailure WHERE Id=1") is true, "halt");
            Assert.Equal(5, await ScalarAsync(sql, "SELECT Attempts FROM PipelineFailure WHERE Id=1"));
            Assert.Equal(false, await ScalarAsync(sql, "SELECT Processed FROM Commands WHERE Id=@id", later));

            await using var connection = await ConnectRabbitAsync();
            await using var channel = await connection.CreateChannelAsync();
            await EventuallyAsync(async () =>
                await channel.BasicGetAsync(Queues.DeadCommands, autoAck: true) is not null, "dead letter");
        }
        finally
        {
            // An operator would do the same: remove the cause, then clear the halt.
            await ScalarAsync(sql, "DELETE Commands WHERE Id=@id; DELETE PipelineFailure", poison);
        }
        await WaitUntilProcessedAsync(later);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string key, OrderRequest? body = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null) message.Content = JsonContent.Create(body);
        message.Headers.Add("Idempotency-Key", key);
        return await api.SendAsync(message);
    }

    private async Task<Guid> PlaceAsync(OrderRequest request, string? key = null)
    {
        using var response = await PostAsync("/orders", key ?? Guid.NewGuid().ToString(), request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("orderId").GetGuid();
    }

    /// <summary>Leaves the book as it was, because the tests share one.</summary>
    private async Task CancelAsync(Guid id)
    {
        using var response = await PostAsync($"/orders/{id}/cancel", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var command = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("commandId").GetGuid();
        await WaitUntilProcessedAsync(command);
        var result = await api.GetFromJsonAsync<JsonElement>($"/commands/{command}");
        Assert.Equal("Cancelled", result.GetProperty("outcome").GetString());
    }

    private Task WaitUntilProcessedAsync(Guid id) => EventuallyAsync(async () =>
        (await api.GetFromJsonAsync<JsonElement>($"/commands/{id}")).GetProperty("status").GetString() == "Processed",
        "processing");

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail($"Timed out waiting for {what}");
    }

    private static async Task<SqlConnection> ConnectSqlAsync()
    {
        var connection = new SqlConnection(Environment.GetEnvironmentVariable("ConnectionStrings__Exchange"));
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql, Guid? id = null)
    {
        using var command = new SqlCommand(sql, connection);
        if (id is not null) command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteScalarAsync();
    }

    private static Task<IConnection> ConnectRabbitAsync() => new ConnectionFactory
    {
        HostName = "rabbit",
        UserName = "exchange",
        Password = Environment.GetEnvironmentVariable("RabbitPassword")!
    }.CreateConnectionAsync();
}
