using NSubstitute;
namespace Exchange.Tests;

public class OutboxTests
{
    [Fact]
    public async Task FailedPublicationNeverMarksDeliveredAndCanRetry()
    {
        var publisher = Substitute.For<IConfirmedPublisher>(); var marked = 0;
        publisher.Publish(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new IOException("Broker unavailable")));
        await Assert.ThrowsAsync<IOException>(() => OutboxDelivery.PublishThenMark(publisher, "commands", "id", new byte[] { 1 }, () => { marked++; return Task.CompletedTask; }, default));
        Assert.Equal(0, marked);
        publisher.Publish(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        await OutboxDelivery.PublishThenMark(publisher, "commands", "id", new byte[] { 1 }, () => { marked++; return Task.CompletedTask; }, default);
        Assert.Equal(1, marked);
        await publisher.Received(2).Publish("commands", "id", Arg.Any<ReadOnlyMemory<byte>>(), default);
    }
}
