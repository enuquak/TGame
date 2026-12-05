using TGame.Business;

namespace TGame.Server.Logic;

internal sealed record Listing(MarketOrder Order, string SellerHost, string BuyerHost, string Attempt, long Revision)
{
    internal Listing Advance(MarketStage stage, string? buyer = null, string? host = null, string? attempt = null)
    {
        var next = Order.Clone();
        next.Stage = stage;
        next.Buyer = buyer ?? next.Buyer;
        return new(next, SellerHost, host ?? BuyerHost, attempt ?? Attempt, checked(Revision + 1));
    }
}

internal interface IMarketOrders
{
    Task<Listing> InsertOrReadAsync(Listing order, CancellationToken stop);
    Task<Listing> ReadOrderAsync(string id, CancellationToken stop);
    Task<bool> ReplaceAsync(Listing previous, Listing next, CancellationToken stop);
    Task<List<Listing>> PageAsync(MarketAction action, string owner, string cursor, int limit, CancellationToken stop);
}
