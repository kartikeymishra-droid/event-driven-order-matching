using System.Text;
using System.Text.Json;
using Exchange.Domain;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;

public sealed record DurableCommand(Guid Id, long Sequence, string Payload);
public sealed record Execution(Guid CommandId, int Index, Fill Fill);
public sealed record EngineState(Order[] Orders, Execution[] Executions, Dictionary<Guid, string>? Outcomes = null);
public sealed class Pipeline(IConfiguration configuration, ILogger<Pipeline> log) : BackgroundService
{
    private string Connection => configuration.GetConnectionString("Exchange")!;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Run(stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested) { log.LogError(e, "Pipeline disconnected; replay required before next processing attempt"); await Task.Delay(2000, stoppingToken); }
        }
    }
    private async Task Run(CancellationToken token)
    {
        var factory = new ConnectionFactory { HostName = configuration["RabbitHost"] ?? "rabbit", UserName = "exchange", Password = configuration["RabbitPassword"]! };
        await using var connection = await factory.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
        var publisher = new ConfirmedPublisher(channel);
        await channel.QueueDeclareAsync("commands", true, false, false, cancellationToken: token);
        await channel.QueueDeclareAsync("commands.dead", true, false, false, cancellationToken: token);
        await channel.QueueDeclareAsync("market", true, false, false, cancellationToken: token);
        while (!token.IsCancellationRequested)
        {
            await using var sql = new SqlConnection(Connection); await sql.OpenAsync(token);
            // One database session lock fences all replicas and serializes publication/processing.
            using var gate = new SqlCommand("DECLARE @r int; EXEC @r=sp_getapplock @Resource='exchange-pipeline',@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=1000; SELECT @r", sql);
            if (Convert.ToInt32(await gate.ExecuteScalarAsync(token)) < 0) continue;
            try
            {
                var marketEvents = new List<(long Version, string Payload)>();
                using (var query = new SqlCommand("SELECT Version,Payload FROM MarketOutbox WHERE Published=0 ORDER BY Version", sql))
                using (var reader = await query.ExecuteReaderAsync(token)) while (await reader.ReadAsync(token)) marketEvents.Add((reader.GetInt64(0), reader.GetString(1)));
                foreach (var item in marketEvents)
                {
                    await channel.BasicPublishAsync("", "market", true, new BasicProperties { Persistent = true, MessageId = item.Version.ToString() }, Encoding.UTF8.GetBytes(item.Payload), token);
                    using var mark = new SqlCommand("UPDATE MarketOutbox SET Published=1 WHERE Version=@version", sql); mark.Parameters.AddWithValue("@version", item.Version); await mark.ExecuteNonQueryAsync(token);
                }
                var pending = new List<Guid>();
                using (var query = new SqlCommand("SELECT Id FROM Commands WHERE Published=0 ORDER BY Sequence", sql))
                using (var reader = await query.ExecuteReaderAsync(token)) while (await reader.ReadAsync(token)) pending.Add(reader.GetGuid(0));
                foreach (var id in pending)
                {
                    await OutboxDelivery.PublishThenMark(publisher, "commands", id.ToString(), Encoding.UTF8.GetBytes(id.ToString()), async () =>
                    {
                        using var mark = new SqlCommand("UPDATE Commands SET Published=1 WHERE Id=@id", sql);
                        mark.Parameters.AddWithValue("@id", id);
                        await mark.ExecuteNonQueryAsync(token);
                    }, token);
                }
                using (var halt = new SqlCommand("SELECT Halted FROM PipelineFailure WHERE Id=1", sql))
                    if (await halt.ExecuteScalarAsync(token) is true) { await Task.Delay(1000, token); continue; }
                var delivery = await channel.BasicGetAsync("commands", false, token);
                if (delivery is not null)
                {
                    // Messages are durable wakeups. SQL sequence, rather than arrival order, is authoritative.
                    try
                    {
                        await Process(sql, token);
                        using var reset = new SqlCommand("DELETE PipelineFailure WHERE Id=1", sql); await reset.ExecuteNonQueryAsync(token);
                    }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        using var failure = new SqlCommand("UPDATE PipelineFailure SET Attempts=Attempts+1,Halted=CASE WHEN Attempts>=4 THEN 1 ELSE 0 END,LastFailureAt=SYSUTCDATETIME() WHERE Id=1; IF @@ROWCOUNT=0 INSERT PipelineFailure VALUES(1,1,0,SYSUTCDATETIME()); SELECT Attempts FROM PipelineFailure WHERE Id=1", sql);
                        var attempts = Convert.ToInt32(await failure.ExecuteScalarAsync(token));
                        log.LogError(e, "Matching attempt {Attempt} failed; ordering is blocked", attempts);
                        if (attempts >= 5)
                        {
                            await channel.BasicPublishAsync("", "commands.dead", true, new BasicProperties { Persistent = true, MessageId = delivery.BasicProperties.MessageId }, delivery.Body, token);
                            await channel.BasicAckAsync(delivery.DeliveryTag, false, token);
                        }
                        else await channel.BasicNackAsync(delivery.DeliveryTag, false, true, token);
                        await Task.Delay(1000, token); continue;
                    }
                    await channel.BasicAckAsync(delivery.DeliveryTag, false, token);
                }
            }
            finally { using var release = new SqlCommand("EXEC sp_releaseapplock @Resource='exchange-pipeline',@LockOwner='Session'", sql); await release.ExecuteNonQueryAsync(token); }
            await Task.Delay(100, token);
        }
    }
    private static async Task Process(SqlConnection sql, CancellationToken token)
    {
        var commands = new List<DurableCommand>();
        using (var query = new SqlCommand("SELECT Id,Sequence,Payload FROM Commands ORDER BY Sequence", sql))
        using (var reader = await query.ExecuteReaderAsync(token)) while (await reader.ReadAsync(token)) commands.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2)));
        var books = new Dictionary<string, Book> { ["ALFA"] = new("ALFA"), ["BETA"] = new("BETA") };
        var fills = new List<Execution>();
        var outcomes = new Dictionary<Guid, string>();
        // Fresh replay on every attempt means a failed commit can never leave divergent in-memory state.
        foreach (var command in commands)
        {
            using var document = JsonDocument.Parse(command.Payload);
            var root = document.RootElement;
            if (root.TryGetProperty("CancelId", out var cancel))
            {
                var id = cancel.GetGuid(); var results = books.Values.Select(book => book.Cancel(id)).ToArray(); outcomes[command.Id] = results.FirstOrDefault(result => result != "Unknown") ?? "Unknown";
            }
            else
            {
                var request = JsonSerializer.Deserialize<OrderRequest>(command.Payload)!;
                var order = new Order(command.Id, request.Symbol, request.Side, request.Kind, request.Quantity, request.Price, command.Sequence);
                var executions = books[request.Symbol].Submit(order);
                fills.AddRange(executions.Select((fill, index) => new Execution(command.Id, index, fill))); outcomes[command.Id] = "Processed";
            }
        }
        var state = new EngineState(books.Values.SelectMany(b => b.Orders).ToArray(), fills.ToArray(), outcomes);
        await using var tx = (SqlTransaction)await sql.BeginTransactionAsync(token);
        using var save = new SqlCommand("UPDATE EngineState SET Payload=@payload,Version=@version WHERE Id=1; IF @@ROWCOUNT=0 INSERT EngineState(Id,Payload,Version) VALUES(1,@payload,@version); UPDATE Commands SET Processed=1 WHERE Sequence<=@version; IF NOT EXISTS(SELECT 1 FROM MarketOutbox WHERE Version=@version) INSERT MarketOutbox(Version,Payload) VALUES(@version,@event)", sql, tx);
        save.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(state)); save.Parameters.AddWithValue("@version", commands.LastOrDefault()?.Sequence ?? 0);
        save.Parameters.AddWithValue("@event", JsonSerializer.Serialize(new MarketEvent(commands.LastOrDefault()?.Sequence ?? 0, state)));
        await save.ExecuteNonQueryAsync(token); foreach (var execution in fills)
        {
            using var persist = new SqlCommand("IF NOT EXISTS(SELECT 1 FROM Executions WHERE CommandId=@id AND FillIndex=@index) INSERT Executions VALUES(@id,@index,@maker,@taker,@quantity,@price)", sql, tx);
            persist.Parameters.AddWithValue("@id", execution.CommandId); persist.Parameters.AddWithValue("@index", execution.Index);
            persist.Parameters.AddWithValue("@maker", execution.Fill.Maker); persist.Parameters.AddWithValue("@taker", execution.Fill.Taker);
            persist.Parameters.AddWithValue("@quantity", execution.Fill.Quantity);
            var priceParameter = persist.Parameters.Add("@price", System.Data.SqlDbType.Decimal); priceParameter.Precision = 38; priceParameter.Scale = 2; priceParameter.Value = execution.Fill.Price;
            await persist.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
    }
}
