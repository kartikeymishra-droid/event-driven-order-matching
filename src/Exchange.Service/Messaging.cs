using RabbitMQ.Client;

namespace Exchange.Service;

public static class Queues
{
    public const string Commands = "commands";
    public const string DeadCommands = "commands.dead";
    public const string Market = "market";
    public const string DeadMarket = "market.dead";
}

public static class Rabbit
{
    public static Task<IConnection> ConnectAsync(IConfiguration configuration, CancellationToken token) =>
        new ConnectionFactory
        {
            HostName = configuration["RabbitHost"] ?? "rabbit",
            UserName = "exchange",
            Password = configuration["RabbitPassword"]
                ?? throw new InvalidOperationException("RabbitPassword is required")
        }.CreateConnectionAsync(token);

    /// <summary>With confirm tracking, a publish completes only after the broker has taken the message.</summary>
    public static async Task<IChannel> OpenChannelAsync(IConnection connection, string[] queues, CancellationToken token)
    {
        var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
        foreach (var queue in queues)
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: token);
        return channel;
    }
}

public interface IConfirmedPublisher
{
    Task Publish(string queue, string id, ReadOnlyMemory<byte> payload, CancellationToken token);
}

public sealed class ConfirmedPublisher(IChannel channel) : IConfirmedPublisher
{
    public async Task Publish(string queue, string id, ReadOnlyMemory<byte> payload, CancellationToken token) =>
        await channel.BasicPublishAsync("", queue, mandatory: true,
            new BasicProperties { Persistent = true, MessageId = id }, payload, token);
}

public static class OutboxDelivery
{
    /// <summary>Marks only after the broker confirmed. A crash in between publishes twice, never zero times.</summary>
    public static async Task PublishThenMark(IConfirmedPublisher publisher, string queue, string id,
        ReadOnlyMemory<byte> payload, Func<Task> mark, CancellationToken token)
    {
        await publisher.Publish(queue, id, payload, token);
        await mark();
    }
}
