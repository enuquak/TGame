using TGame.Business;

namespace TGame.Server.Logic;

internal sealed record Listing(MarketOrder Order, string SellerHost, string BuyerHost, string Attempt, long Revision)
{
    // 挂单方先托管，接单方再支付。买卖双方字段始终保持真实的货物流向。
    internal string Maker => Order.Wanted ? Order.Buyer : Order.Seller;
    internal string Taker => Order.Wanted ? Order.Seller : Order.Buyer;
    internal string MakerHost => Order.Wanted ? BuyerHost : SellerHost;
    internal string TakerHost => Order.Wanted ? SellerHost : BuyerHost;
    internal (string Item, int Amount) Offer => Order.Wanted ? (Order.Currency, Order.Price) : (Order.Item, Order.Quantity);
    internal (string Item, int Amount) Ask => Order.Wanted ? (Order.Item, Order.Quantity) : (Order.Currency, Order.Price);

    internal Listing Advance(MarketStage stage, string? taker = null, string? host = null, string? attempt = null)
    {
        var next = Order.Clone();
        next.Stage = stage;
        var result = this with { Order = next, Attempt = attempt ?? Attempt, Revision = checked(Revision + 1) };
        if (taker == null)
        {
            return result;
        }
        if (next.Wanted)
        {
            next.Seller = taker;
            return result with { SellerHost = host! };
        }
        next.Buyer = taker;
        return result with { BuyerHost = host! };
    }
}

internal interface IMarketOrders
{
    Task<Listing> InsertOrReadAsync(Listing order, CancellationToken stop);
    Task<Listing> ReadOrderAsync(string id, CancellationToken stop);
    Task<bool> ReplaceAsync(Listing previous, Listing next, CancellationToken stop);
    Task<List<Listing>> PageAsync(MarketAction action, string owner, string cursor, int limit, CancellationToken stop);
}
