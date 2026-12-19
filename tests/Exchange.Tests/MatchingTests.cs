using Exchange.Domain;
namespace Exchange.Tests;

public class MatchingTests
{
    private static Order O(Side side, int quantity, decimal? price, long seq) => new(Guid.NewGuid(), "ALFA", side, price == null ? Kind.Market : Kind.Limit, quantity, price, seq);
    [Fact]
    public void PriceTimeAndPartialFill()
    {
        var b = new Book("ALFA");
        var a = O(Side.Sell, 5, 10, 1); var c = O(Side.Sell, 7, 10, 2); var expensive = O(Side.Sell, 2, 11, 3);
        b.Submit(a); b.Submit(c); b.Submit(expensive);
        var fills = b.Submit(O(Side.Buy, 8, 11, 4));
        Assert.Equal(new[] { a.Id, c.Id }, fills.Select(f => f.Maker));
        Assert.All(fills, f => Assert.Equal(10, f.Price)); Assert.Equal(4, c.Remaining);
        Assert.Equal("Cancelled", b.Cancel(c.Id)); Assert.Equal(Status.Filled, a.Status);
    }
    [Fact]
    public void MarketRemainderCancels()
    {
        var b = new Book("ALFA"); b.Submit(O(Side.Sell, 2, 10, 1));
        var market = O(Side.Buy, 5, null, 2); Assert.Single(b.Submit(market));
        Assert.Equal(3, market.Remaining); Assert.Equal(Status.Cancelled, market.Status);
        Assert.Equal("Unknown", b.Cancel(Guid.NewGuid()));
    }
    [Fact]
    public void SeededConservation()
    {
        var random = new Random(1729); var b = new Book("ALFA"); long executed = 0;
        for (int i = 1; i <= 1000; i++)
        {
            var o = O(random.Next(2) == 0 ? Side.Buy : Side.Sell, random.Next(1, 100), random.Next(5) == 0 ? null : random.Next(8, 13), i);
            var remaining = b.Orders.ToDictionary(x => x.Id, x => x.Remaining);
            remaining[o.Id] = o.Quantity;
            foreach (var fill in b.Submit(o))
            {
                Assert.InRange(fill.Quantity, 1, Math.Min(remaining[fill.Maker], remaining[fill.Taker]));
                remaining[fill.Maker] -= fill.Quantity;
                remaining[fill.Taker] -= fill.Quantity;
                executed += fill.Quantity;
            }
            if (random.Next(4) == 0) b.Cancel(b.Orders.ElementAt(random.Next(b.Orders.Count)).Id);
            Assert.All(b.Orders, x => Assert.InRange(x.Remaining, 0, x.Quantity));
            Assert.Equal(2 * executed, b.Orders.Sum(x => (long)x.Quantity - x.Remaining));
        }
    }
    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 1.001)]
    public void InvalidOrders(int qty, decimal price) => Assert.Throws<ArgumentException>(() => new Book("ALFA").Submit(O(Side.Buy, qty, price, 1)));
}
