using Exchange.Domain;
namespace Exchange.Tests;

public class AdditionalMatchingTests
{
    private static Order O(Side side, int qty, decimal? price, long sequence, string symbol = "ALFA") => new(Guid.NewGuid(), symbol, side, price is null ? Kind.Market : Kind.Limit, qty, price, sequence);
    [Fact]
    public void BetterPricePrecedesEarlierOrderAndSweepsLevels()
    {
        var book = new Book("ALFA"); var expensive = O(Side.Sell, 2, 12, 1); var cheap = O(Side.Sell, 3, 10, 2);
        book.Submit(expensive); book.Submit(cheap); var fills = book.Submit(O(Side.Buy, 5, 12, 3));
        Assert.Equal(new[] { cheap.Id, expensive.Id }, fills.Select(f => f.Maker)); Assert.Equal(new decimal[] { 10, 12 }, fills.Select(f => f.Price));
    }
    [Fact]
    public void SellSelectsHighestBid()
    {
        var book = new Book("ALFA"); book.Submit(O(Side.Buy, 2, 10, 1)); var best = O(Side.Buy, 2, 11, 2); book.Submit(best);
        var fill = Assert.Single(book.Submit(O(Side.Sell, 1, null, 3))); Assert.Equal(best.Id, fill.Maker); Assert.Equal(11, fill.Price);
    }
    [Fact]
    public void CancelOutcomesPreserveCompletedQuantity()
    {
        var book = new Book("ALFA"); var maker = O(Side.Sell, 5, 10, 1); book.Submit(maker); book.Submit(O(Side.Buy, 2, 10, 2));
        Assert.Equal("Cancelled", book.Cancel(maker.Id)); Assert.Equal(3, maker.Remaining); Assert.Equal("Cancelled", book.Cancel(maker.Id));
        var filled = O(Side.Sell, 1, 10, 3); book.Submit(filled); book.Submit(O(Side.Buy, 1, null, 4)); Assert.Equal("Filled", book.Cancel(filled.Id));
        Assert.Equal("Unknown", book.Cancel(Guid.NewGuid()));
    }
    [Fact]
    public void NoLiquidityMarketCancelsEntireQuantity()
    {
        var book = new Book("ALFA"); var market = O(Side.Buy, 5, null, 1); Assert.Empty(book.Submit(market)); Assert.Equal(Status.Cancelled, market.Status); Assert.Equal(5, market.Remaining);
    }
    [Fact]
    public void DuplicateAndOutOfOrderAreRejected()
    {
        var book = new Book("ALFA"); var order = O(Side.Buy, 1, 10, 2); book.Submit(order);
        Assert.Throws<InvalidOperationException>(() => book.Submit(order)); Assert.Throws<InvalidOperationException>(() => book.Submit(O(Side.Buy, 1, 10, 1)));
    }
    [Fact]
    public void InvalidSymbolAndMarketPriceAreRejected()
    {
        Assert.Throws<ArgumentException>(() => Book.Validate(O(Side.Buy, 1, 10, 1, "REAL")));
        Assert.Throws<ArgumentException>(() => Book.Validate(new(Guid.NewGuid(), "ALFA", Side.Buy, Kind.Market, 1, 10, 1)));
    }
}
