using RabbitMQ.Client;

public interface IConfirmedPublisher
{
    Task Publish(string queue, string id, ReadOnlyMemory<byte> payload, CancellationToken token);
}
public sealed class ConfirmedPublisher(IChannel channel) : IConfirmedPublisher
{
    public async Task Publish(string queue, string id, ReadOnlyMemory<byte> payload, CancellationToken token) =>
        await channel.BasicPublishAsync("", queue, true, new BasicProperties { Persistent = true, MessageId = id }, payload, token);
}
public static class OutboxDelivery
{
    public static async Task PublishThenMark(IConfirmedPublisher publisher, string queue, string id, ReadOnlyMemory<byte> payload, Func<Task> mark, CancellationToken token)
    {
        await publisher.Publish(queue, id, payload, token);
        await mark();
    }
}
