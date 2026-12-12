using System.Text.Json;
using System.Text.Json.Nodes;
using TGame.Business;

namespace TGame.Client;

public sealed partial class GameSession
{
    public async Task<MarketResult> MarketAsync(MarketAction action = MarketAction.Browse, string cursor = "",
        string orderId = "", string item = "", int quantity = 0, int price = 0)
    {
        var data = new JsonObject
        {
            ["action"] = action.ToString().ToLowerInvariant(), ["cursor"] = cursor, ["orderId"] = orderId,
            ["item"] = item, ["quantity"] = quantity, ["price"] = price
        };
        var page = action is MarketAction.Browse or MarketAction.Mine or MarketAction.Pending;
        var result = page
            ? await main.CallAsync(GateOperation.Market, data, stop)
            : await WriteAsync(main, GateOperation.Market, data);
        var market = result.Deserialize(GameJson.Default.MarketResult) ?? throw Wire.Missing("orders");
        if (!page && (market.Orders.Count != 1 || orderId.Length > 0 && market.Orders[0].Id != orderId))
        {
            throw new InvalidDataException("交易所回执与订单不符。");
        }
        return market;
    }
}
