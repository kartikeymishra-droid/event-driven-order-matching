using System.Text;
using RabbitMQ.Client;

namespace Exchange.Service;

/// <summary>
/// The matching engine role: relays both outboxes to RabbitMQ and turns the command log into results.
/// Messages are only wakeups. The SQL sequence, not arrival order, decides what happens first.
/// </summary>
public sealed class Pipeline(ExchangeDatabase database, IConfiguration configuration, ILogger<Pipeline> log)
    : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(1);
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
                log.LogError(e, "Pipeline disconnected; reconnecting");
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        await using var connection = await Rabbit.ConnectAsync(configuration, token);
        await using var channel = await Rabbit.OpenChannelAsync(connection,
            [Queues.Commands, Queues.DeadCommands, Queues.Market], token);
        while (!token.IsCancellationRequested)
        {
            var delay = await RunOnceAsync(channel, token);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
        }
    }

    /// <summary>One round under the lock. Returns how long to wait before the next one.</summary>
    private async Task<TimeSpan> RunOnceAsync(IChannel channel, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        var store = new EngineStore(connection);
        if (!await store.TryLockAsync(token)) return TimeSpan.Zero; // it already waited for the lock
        try
        {
            await RelayOutboxesAsync(store, new ConfirmedPublisher(channel), token);
            if (await store.IsHaltedAsync(token)) return FailureDelay;
            var wakeup = await channel.BasicGetAsync(Queues.Commands, autoAck: false, token);
            return wakeup is null ? IdleDelay : await HandleAsync(wakeup, store, channel, token);
        }
        finally
        {
            await store.UnlockAsync(token);
        }
    }

    private static async Task RelayOutboxesAsync(EngineStore store, ConfirmedPublisher publisher, CancellationToken token)
    {
        foreach (var (version, payload) in await store.UnpublishedMarketEventsAsync(token))
            await OutboxDelivery.PublishThenMark(publisher, Queues.Market, version.ToString(),
                Encoding.UTF8.GetBytes(payload), () => store.MarkMarketEventPublishedAsync(version, token), token);
        foreach (var id in await store.UnpublishedCommandsAsync(token))
            await OutboxDelivery.PublishThenMark(publisher, Queues.Commands, id.ToString(),
                Encoding.UTF8.GetBytes(id.ToString()), () => store.MarkCommandPublishedAsync(id, token), token);
    }

    private async Task<TimeSpan> HandleAsync(BasicGetResult wakeup, EngineStore store, IChannel channel, CancellationToken token)
    {
        try
        {
            await ProcessAsync(store, token);
            await store.ClearFailuresAsync(token);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            var (attempts, halted) = await store.RecordFailureAsync(token);
            log.LogError(e, "Matching attempt {Attempt} failed; later commands wait", attempts);
            if (halted)
            {
                await new ConfirmedPublisher(channel).Publish(Queues.DeadCommands,
                    wakeup.BasicProperties.MessageId ?? "", wakeup.Body, token);
                await channel.BasicAckAsync(wakeup.DeliveryTag, multiple: false, token);
            }
            else
            {
                await channel.BasicNackAsync(wakeup.DeliveryTag, multiple: false, requeue: true, token);
            }
            return FailureDelay;
        }
        await channel.BasicAckAsync(wakeup.DeliveryTag, multiple: false, token);
        return TimeSpan.Zero;
    }

    private static async Task ProcessAsync(EngineStore store, CancellationToken token)
    {
        // One replay handles every accepted command, so the other wakeups of a burst find nothing to do.
        if (!await store.HasUnprocessedCommandsAsync(token)) return;
        var commands = await store.ReadCommandLogAsync(token);
        await store.SaveAsync(commands[^1].Sequence, Replay.Run(commands), token);
    }
}
