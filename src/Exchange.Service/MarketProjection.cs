using System.Text.Json;
using RabbitMQ.Client;
using StackExchange.Redis;

public sealed record MarketEvent(long Version, EngineState State);
public sealed class MarketProjection(IConfiguration config, ILogger<MarketProjection> log) : BackgroundService
{
    // Fixed-width decimal strings avoid Lua floating-point precision loss for bigint versions.
    public const string UpdateScript = "local old=redis.call('GET',KEYS[1]); if not old or ARGV[1]>old then redis.call('SET',KEYS[1],ARGV[1]); redis.call('SET',KEYS[2],ARGV[2]); return 1 end; return 0";
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var redis = await ConnectionMultiplexer.ConnectAsync(config["Redis"] ?? "redis:6379");
                var db = redis.GetDatabase();
                var factory = new ConnectionFactory { HostName = config["RabbitHost"] ?? "rabbit", UserName = "exchange", Password = config["RabbitPassword"]! };
                await using var connection = await factory.CreateConnectionAsync(token);
                await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
                await channel.QueueDeclareAsync("market", true, false, false, cancellationToken: token);
                await channel.QueueDeclareAsync("market.dead", true, false, false, cancellationToken: token);
                // Redis is disposable: always restore the latest committed SQL snapshot before consuming.
                await using (var sql = new Microsoft.Data.SqlClient.SqlConnection(config.GetConnectionString("Exchange")))
                {
                    await sql.OpenAsync(token);
                    using var query = new Microsoft.Data.SqlClient.SqlCommand("SELECT Version,Payload FROM EngineState WHERE Id=1", sql);
                    using var reader = await query.ExecuteReaderAsync(token);
                    if (await reader.ReadAsync(token)) await Apply(db, new MarketEvent(reader.GetInt64(0), JsonSerializer.Deserialize<EngineState>(reader.GetString(1))!));
                }
                while (!token.IsCancellationRequested)
                {
                    var message = await channel.BasicGetAsync("market", false, token);
                    if (message is null) { await Task.Delay(100, token); continue; }
                    MarketEvent update;
                    try
                    {
                        update = JsonSerializer.Deserialize<MarketEvent>(message.Body.Span) ?? throw new JsonException("Missing market event");
                        if (update.Version < 0 || update.State?.Orders is null || update.State.Executions is null)
                            throw new JsonException("Invalid market event shape");
                    }
                    catch (JsonException e)
                    {
                        // Malformed full-state projections cannot be repaired by retrying the payload.
                        await channel.BasicPublishAsync("", "market.dead", true, new BasicProperties { Persistent = true, MessageId = message.BasicProperties.MessageId }, message.Body, token);
                        await channel.BasicAckAsync(message.DeliveryTag, false, token);
                        log.LogError(e, "Malformed market event {MessageId} parked in market.dead", message.BasicProperties.MessageId);
                        continue;
                    }
                    await Apply(db, update);
                    await channel.BasicAckAsync(message.DeliveryTag, false, token);
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested) { log.LogError(e, "Market projection disconnected; rebuilding on reconnect"); await Task.Delay(2000, token); }
        }
    }
    private static Task<RedisResult> Apply(IDatabase db, MarketEvent update) => db.ScriptEvaluateAsync(UpdateScript, ["market:version", "market:snapshot"], [update.Version.ToString("D20"), JsonSerializer.Serialize(update)]);
}
