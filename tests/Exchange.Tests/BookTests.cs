using Exchange.Domain;

namespace Exchange.Tests;

public class BookTests
{
    private readonly Book book = new("ALFA");
    private long sequence;

    private Order Submit(Side side, int quantity, decimal? price, out IReadOnlyList<Fill> fills)
    {
        var order = NewOrder(side, quantity, price, ++sequence);
        fills = book.Submit(order);
        return order;
    }

    private Order Submit(Side side, int quantity, decimal? price) => Submit(side, quantity, price, out _);

    /// <summary>No price means a market order.</summary>
    private static Order NewOrder(Side side, int quantity, decimal? price, long sequence, string symbol = "ALFA") =>
        new(Guid.NewGuid(), symbol, side, price is null ? Kind.Market : Kind.Limit, quantity, price, sequence);

    [Fact]
    public void SamePriceFillsOldestFirstAndLeavesPartialRemainder()
    {
        var first = Submit(Side.Sell, 5, 10);
        var second = Submit(Side.Sell, 7, 10);
        Submit(Side.Sell, 2, 11);

        Submit(Side.Buy, 8, 11, out var fills);

        Assert.Equal([first.Id, second.Id], fills.Select(fill => fill.Maker));
        Assert.All(fills, fill => Assert.Equal(10, fill.Price));
        Assert.Equal(Status.Filled, first.Status);
        Assert.Equal(Status.PartiallyFilled, second.Status);
        Assert.Equal(4, second.Remaining);
    }

    [Fact]
    public void BetterPriceComesBeforeOlderOrder()
    {
        var expensive = Submit(Side.Sell, 2, 12);
        var cheap = Submit(Side.Sell, 3, 10);

        Submit(Side.Buy, 5, 12, out var fills);

        Assert.Equal([cheap.Id, expensive.Id], fills.Select(fill => fill.Maker));
        Assert.Equal([10m, 12m], fills.Select(fill => fill.Price));
    }

    [Fact]
    public void SellTakesHighestBid()
    {
        Submit(Side.Buy, 2, 10);
        var best = Submit(Side.Buy, 2, 11);

        Submit(Side.Sell, 1, null, out var fills);

        var fill = Assert.Single(fills);
        Assert.Equal((best.Id, 11m), (fill.Maker, fill.Price));
    }

    [Fact]
    public void LimitDoesNotTradeThroughItsPrice()
    {
        Submit(Side.Sell, 5, 11);

        var buy = Submit(Side.Buy, 5, 10, out var fills);

        Assert.Empty(fills);
        Assert.Equal(Status.Open, buy.Status);
    }

    [Theory]
    [InlineData(2, 3)] // some liquidity
    [InlineData(0, 5)] // none
    public void MarketRemainderIsCancelled(int available, int unfilled)
    {
        if (available > 0) Submit(Side.Sell, available, 10);

        var market = Submit(Side.Buy, 5, null);

        Assert.Equal(unfilled, market.Remaining);
        Assert.Equal(Status.Cancelled, market.Status);
    }

    [Fact]
    public void CancelKeepsExecutedQuantityAndCanBeRepeated()
    {
        var maker = Submit(Side.Sell, 5, 10);
        Submit(Side.Buy, 2, 10);

        Assert.Equal("Cancelled", book.Cancel(maker.Id));
        Assert.Equal("Cancelled", book.Cancel(maker.Id));
        Assert.Equal(3, maker.Remaining);
        Submit(Side.Buy, 1, null, out var fills);
        Assert.Empty(fills);
    }

    [Fact]
    public void CancelReportsFilledAndUnknownOrders()
    {
        var filled = Submit(Side.Sell, 1, 10);
        Submit(Side.Buy, 1, null);

        Assert.Equal("Filled", book.Cancel(filled.Id));
        Assert.Equal("Unknown", book.Cancel(Guid.NewGuid()));
    }

    [Fact]
    public void DuplicateAndOutOfOrderSubmissionsAreRejected()
    {
        var order = NewOrder(Side.Buy, 1, 10, sequence: 2);
        book.Submit(order);

        Assert.Throws<InvalidOperationException>(() => book.Submit(order));
        Assert.Throws<InvalidOperationException>(() => book.Submit(order with { Sequence = 3 }));
        Assert.Throws<InvalidOperationException>(() => book.Submit(NewOrder(Side.Buy, 1, 10, sequence: 1)));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 1.001)]
    public void InvalidQuantityOrPriceIsRejected(int quantity, decimal price) =>
        Assert.Throws<ArgumentException>(() => Submit(Side.Buy, quantity, price));

    [Fact]
    public void UnknownSymbolAndPricedMarketOrderAreRejected()
    {
        var valid = NewOrder(Side.Buy, 1, 10, 1);

        Assert.Throws<ArgumentException>(() => Book.Validate(valid with { Symbol = "REAL" }));
        Assert.Throws<ArgumentException>(() => Book.Validate(valid with { Kind = Kind.Market }));
        Assert.Throws<ArgumentException>(() => Book.Validate(valid with { Price = null }));
    }

    [Fact]
    public void RandomOrdersNeverCreateOrLoseQuantity()
    {
        var random = new Random(1729); // fixed seed, so a failure can be reproduced
        var executed = 0L;
        for (var i = 0; i < 1000; i++)
        {
            var before = book.Orders.ToDictionary(order => order.Id, order => order.Remaining);
            var side = random.Next(2) == 0 ? Side.Buy : Side.Sell;
            decimal? price = random.Next(5) == 0 ? null : random.Next(8, 13);
            var taker = Submit(side, random.Next(1, 100), price, out var fills);
            before[taker.Id] = taker.Quantity;
            foreach (var fill in fills)
            {
                Assert.InRange(fill.Quantity, 1, Math.Min(before[fill.Maker], before[fill.Taker]));
                before[fill.Maker] -= fill.Quantity;
                before[fill.Taker] -= fill.Quantity;
                executed += fill.Quantity;
            }
            if (random.Next(4) == 0) book.Cancel(book.Orders.ElementAt(random.Next(book.Orders.Count)).Id);

            Assert.All(book.Orders, order => Assert.InRange(order.Remaining, 0, order.Quantity));
            Assert.Equal(2 * executed, book.Orders.Sum(order => (long)order.Quantity - order.Remaining));
        }
    }
}
