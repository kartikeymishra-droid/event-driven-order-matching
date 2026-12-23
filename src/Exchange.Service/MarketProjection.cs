using System.Text.Json;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace Exchange.Service;

/// <summary>The market data role: keeps the newest engine state in Redis. Redis can be lost at any time.</summary>
public sealed class MarketProjection(
    ExchangeDatabase database, IConnectionMultiplexer redis, IConfiguration configuration, ILogger<MarketProjection> log)
    : BackgroundService
{
    public const string VersionKey = "market:version";
    public const string SnapshotKey = "market:snapshot";

    // Compare-and-set, so a late or repeated event never replaces newer state. Versions are
    // fixed-width strings because Lua numbers lose precision for large integers.
    public const string UpdateScript = """
        local old = redis.call('GET', KEYS[1])
        if not old or ARGV[1] > old then
            redis.call('SET', KEYS[1], ARGV[1])
            redis.call('SET', KEYS[2], ARGV[2])
            return 1
        end
        return 0
        """;

    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(e, "Market projection disconnected; rebuilding on reconnect");
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        await using var connection = await Rabbit.ConnectAsync(configuration, token);
        await using var channel = await Rabbit.OpenChannelAsync(connection, [Queues.Market, Queues.DeadMarket], token);

        // Start from the committed state in SQL, whatever Redis or the queue still hold.
        // Before the first order that is an empty exchange, not an error.
        await ApplyAsync(await database.ReadStateAsync(token) ?? new MarketEvent(0, new([], [])));

        while (!token.IsCancellationRequested)
        {
            var message = await channel.BasicGetAsync(Queues.Market, autoAck: false, token);
            if (message is null)
            {
                await Task.Delay(IdleDelay, token);
                continue;
            }
            var id = message.BasicProperties.MessageId;
            if (Parse(message.Body) is { } update)
            {
                await ApplyAsync(update);
            }
            else
            {
                // Retrying cannot repair it, and the next event carries the full state anyway.
                await new ConfirmedPublisher(channel).Publish(Queues.DeadMarket, id ?? "", message.Body, token);
                log.LogError("Malformed market event {MessageId} moved to {Queue}", id, Queues.DeadMarket);
            }
            await channel.BasicAckAsync(message.DeliveryTag, multiple: false, token);
        }
    }

    /// <summary>Returns null for anything that is not a complete market event.</summary>
    public static MarketEvent? Parse(ReadOnlyMemory<byte> body)
    {
        try
        {
            var update = JsonSerializer.Deserialize<MarketEvent>(body.Span);
            return update is { Version: >= 0, State: { Orders: not null, Executions: not null } } ? update : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task ApplyAsync(MarketEvent update) => redis.GetDatabase().ScriptEvaluateAsync(
        UpdateScript, [VersionKey, SnapshotKey], [update.Version.ToString("D20"), JsonSerializer.Serialize(update)]);
}
