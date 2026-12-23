using System.Text;
using System.Text.Json;
using Exchange.Domain;
using Exchange.Service;

namespace Exchange.Tests;

public class ReplayTests
{
    private readonly List<DurableCommand> log = [];

    private Guid Add(object payload)
    {
        var command = new DurableCommand(Guid.NewGuid(), log.Count + 1, JsonSerializer.Serialize(payload));
        log.Add(command);
        return command.Id;
    }

    private Guid Place(Side side, int quantity, decimal? price, string symbol = "ALFA") =>
        Add(new OrderRequest(symbol, side, price is null ? Kind.Market : Kind.Limit, quantity, price));

    [Fact]
    public void SameLogGivesSameState()
    {
        Place(Side.Sell, 5, 10);
        Place(Side.Sell, 5, 11);
        Place(Side.Buy, 7, 11);

        Assert.Equal(JsonSerializer.Serialize(Replay.Run(log)), JsonSerializer.Serialize(Replay.Run(log)));
    }

    [Fact]
    public void ExecutionsAreNumberedWithinTheirCommand()
    {
        var first = Place(Side.Sell, 5, 10);
        var second = Place(Side.Sell, 5, 11);
        var taker = Place(Side.Buy, 7, 11);

        Assert.Equal(
            [new(taker, 0, new(first, taker, 5, 10)), new(taker, 1, new(second, taker, 2, 11))],
            Replay.Run(log).Executions);
    }

    [Fact]
    public void SymbolsDoNotTradeWithEachOther()
    {
        Place(Side.Sell, 5, 10, "ALFA");
        Place(Side.Buy, 5, 10, "BETA");

        Assert.Empty(Replay.Run(log).Executions);
    }

    [Fact]
    public void OutcomesBelongToTheCancellingCommand()
    {
        var open = Place(Side.Sell, 5, 10, "BETA");
        var cancelled = Add(new CancelRequest(open));
        var unknown = Add(new CancelRequest(Guid.NewGuid()));

        var outcomes = Replay.Run(log).Outcomes!;

        Assert.Equal("Processed", outcomes[open]);
        Assert.Equal("Cancelled", outcomes[cancelled]);
        Assert.Equal("Unknown", outcomes[unknown]);
    }

    [Fact]
    public void UnreadableCommandStopsTheReplay()
    {
        log.Add(new(Guid.NewGuid(), 1, "invalid-json"));

        Assert.ThrowsAny<JsonException>(() => Replay.Run(log));
    }

    [Theory]
    [InlineData("not json", false)]
    [InlineData("null", false)]
    [InlineData("""{"Version":1}""", false)]
    [InlineData("""{"Version":-1,"State":{"Orders":[],"Executions":[]}}""", false)]
    [InlineData("""{"Version":1,"State":{"Orders":[],"Executions":[]}}""", true)]
    public void OnlyCompleteMarketEventsAreAccepted(string body, bool accepted) =>
        Assert.Equal(accepted, MarketProjection.Parse(Encoding.UTF8.GetBytes(body)) is not null);
}
