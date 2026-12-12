using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed class MarketExchange(IMarketOrders orders, ServerConfiguration config,
    Func<string, MarketAsset, CancellationToken, Task<MarketAck>> transfer)
{
    private const int PageSize = 30;

    internal async Task<MarketResult> ExecuteAsync(string owner, string host, MarketCommand command, CancellationToken stop)
    {
        var result = new MarketResult { Currency = config.MarketCurrency ??
            throw Error(StatusCode.FailedPrecondition, "Market currency is not configured.") };
        if (command.Action is MarketAction.Browse or MarketAction.Mine or MarketAction.Pending)
        {
            var rows = await orders.PageAsync(command.Action, owner, command.Cursor, PageSize + 1, stop);
            result.Orders.AddRange(rows.Take(PageSize).Select(row => row.Order));
            if (rows.Count > PageSize)
            {
                result.Cursor = rows[PageSize - 1].Order.Id;
            }
            return result;
        }

        Listing row;
        if (command.Action is MarketAction.List or MarketAction.Request)
        {
            RequireNonce(command.RequestId);
            if (command.Quantity <= 0 || command.Price <= 0 || command.Item == result.Currency || !config.Items.ContainsKey(command.Item))
            {
                throw Error(StatusCode.InvalidArgument, "Expected a catalog item, positive quantity and total price.");
            }
            var wanted = command.Action == MarketAction.Request;
            var proposed = new MarketOrder
            {
                Id = owner + ":" + command.RequestId, Wanted = wanted,
                Item = command.Item, Price = command.Price, Quantity = command.Quantity, Currency = result.Currency
            };
            Listing listing;
            if (wanted)
            {
                proposed.Buyer = owner;
                listing = new Listing(proposed, "", host, "", 0);
            }
            else
            {
                proposed.Seller = owner;
                listing = new Listing(proposed, host, "", "", 0);
            }
            row = await orders.InsertOrReadAsync(listing, stop);
            if (row.Order.Wanted != wanted ||
                row.Order.Item != command.Item ||
                row.Order.Quantity != command.Quantity ||
                row.Order.Price != command.Price)
            {
                throw Error(StatusCode.AlreadyExists, "Listing request conflicts with its original order.");
            }
        }
        else
        {
            row = await orders.ReadOrderAsync(command.OrderId, stop);
            row = await ClaimAsync(row, owner, host, command, stop);
        }

        row = await ResumeAsync(row, stop);
        if (row.Order.Stage == MarketStage.Rejected ||
            (command.Action is MarketAction.Buy or MarketAction.Supply && (row.Order.Stage != MarketStage.Sold || row.Taker != owner)))
        {
            throw Error(StatusCode.FailedPrecondition, "Order unavailable or insufficient inventory.");
        }
        result.Orders.Add(row.Order);
        return result;
    }

    private async Task<Listing> ClaimAsync(Listing row, string owner, string host, MarketCommand command, CancellationToken stop)
    {
        while (true)
        {
            Listing next;
            var order = row.Order;
            switch (command.Action)
            {
                case MarketAction.Buy when !order.Wanted:
                case MarketAction.Supply when order.Wanted:
                    RequireNonce(command.RequestId);
                    if (row.Maker == owner)
                    {
                        throw Error(StatusCode.PermissionDenied, "Cannot purchase your own listing.");
                    }
                    if (row.Taker == owner && row.Attempt == command.RequestId)
                    {
                        return row;
                    }
                    if (order.Stage != MarketStage.Open)
                    {
                        throw Error(StatusCode.FailedPrecondition, "Order is not open.");
                    }
                    next = row.Advance(MarketStage.Charging, owner, host, command.RequestId);
                    break;
                case MarketAction.Cancel when row.Maker == owner:
                    if (order.Stage is MarketStage.Cancelled or MarketStage.Returning)
                    {
                        return row;
                    }
                    if (order.Stage != MarketStage.Open)
                    {
                        throw Error(StatusCode.FailedPrecondition, "Only open orders can be cancelled.");
                    }
                    next = row.Advance(MarketStage.Returning);
                    break;
                case MarketAction.Resume when order.Seller == owner || order.Buyer == owner:
                    return row;
                default:
                    throw Error(StatusCode.PermissionDenied, "Only participants may operate on an order.");
            }
            if (await orders.ReplaceAsync(row, next, stop))
            {
                return next;
            }
            row = await orders.ReadOrderAsync(order.Id, stop);
        }
    }

    internal async Task<Listing> ResumeAsync(Listing row, CancellationToken stop)
    {
        while (true)
        {
            var order = row.Order;
            async Task<MarketAck> Move(string host, string actor, string leg, string item, long delta)
            {
                var ack = await transfer(host, new MarketAsset { Owner = actor, Receipt = order.Id + "/" + leg, Item = item, Delta = delta }, stop);
                if (ack.Item != item || ack.Delta != delta || (delta > 0 && !ack.Applied))
                {
                    throw Error(StatusCode.DataLoss, "Unexpected market asset receipt.");
                }
                return ack;
            }
            Listing next;
            switch (order.Stage)
            {
                case MarketStage.Escrow:
                    var stock = await Move(row.MakerHost, row.Maker, "escrow", row.Offer.Item, -row.Offer.Amount);
                    next = row.Advance(stock.Applied ? MarketStage.Open : MarketStage.Rejected);
                    break;
                case MarketStage.Charging:
                    var paid = await Move(row.TakerHost, row.Taker, "charge/" + row.Attempt, row.Ask.Item, -row.Ask.Amount);
                    next = paid.Applied ? row.Advance(MarketStage.Delivering) : row.Advance(MarketStage.Open, "", "", "");
                    break;
                case MarketStage.Delivering:
                    await Move(row.BuyerHost, order.Buyer, "deliver", order.Item, order.Quantity);
                    next = row.Advance(MarketStage.Paying);
                    break;
                case MarketStage.Paying:
                    await Move(row.SellerHost, order.Seller, "pay", order.Currency, order.Price);
                    next = row.Advance(MarketStage.Sold);
                    break;
                case MarketStage.Returning:
                    await Move(row.MakerHost, row.Maker, "return", row.Offer.Item, row.Offer.Amount);
                    next = row.Advance(MarketStage.Cancelled);
                    break;
                default:
                    return row;
            }
            if (await orders.ReplaceAsync(row, next, stop))
            {
                row = next;
            }
            else
            {
                row = await orders.ReadOrderAsync(order.Id, stop);
            }
        }
    }

    private static void RequireNonce(string nonce)
    {
        if (!Guid.TryParseExact(nonce, "N", out _) || nonce.Length != 32)
        {
            throw Error(StatusCode.InvalidArgument, "A stable request UUID (N format) is required.");
        }
    }

    private static RpcException Error(StatusCode code, string detail) => new(new Status(code, detail));
}
