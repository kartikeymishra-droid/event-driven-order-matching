using Exchange.Service;
using NSubstitute;

namespace Exchange.Tests;

public class OutboxTests
{
    private readonly IConfirmedPublisher publisher = Substitute.For<IConfirmedPublisher>();
    private int marked;

    private Task Deliver() => OutboxDelivery.PublishThenMark(publisher, "commands", "id", new byte[] { 1 }, () =>
    {
        marked++;
        return Task.CompletedTask;
    }, CancellationToken.None);

    [Fact]
    public async Task FailedPublicationIsNotMarkedAndCanBeRetried()
    {
        publisher.Publish("", "", default, default).ReturnsForAnyArgs(
            Task.FromException(new IOException("Broker unavailable")), Task.CompletedTask);

        await Assert.ThrowsAsync<IOException>(Deliver);
        Assert.Equal(0, marked);

        await Deliver();
        Assert.Equal(1, marked);
        await publisher.Received(2).Publish("commands", "id", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
    }
}
