using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateMarket
{
    Task<MarketResult> MarketAsync(Guid session, GatePlayer player, MarketCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateMarket
{
    public Task<MarketResult> MarketAsync(Guid session, GatePlayer player, MarketCommand command, CancellationToken stop) =>
        CallAsync<MarketResult>(player.BaseHost, new GateMarket { Control = Control(Get(session), player), Command = command }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record MarketInput(string Action, string OrderId = "", string RequestId = "", string Item = "",
        int Quantity = 0, int Price = 0, string Cursor = "");

    private async Task<object> MarketAsync(GateWire.Request request, CancellationToken stop)
    {
        if (backend is not IGateMarket market || player == null)
        {
            throw GateWire.WrongState();
        }
        var input = request.Read<MarketInput>();
        var action = input.Action switch
        {
            "browse" => MarketAction.Browse,
            "mine" => MarketAction.Mine,
            "pending" => MarketAction.Pending,
            "list" => MarketAction.List,
            "request" => MarketAction.Request,
            "supply" => MarketAction.Supply,
            "buy" => MarketAction.Buy,
            "cancel" => MarketAction.Cancel,
            "resume" => MarketAction.Resume,
            _ => throw GateWire.Invalid()
        };
        var result = await market.MarketAsync(login.SessionId, player, new MarketCommand
        {
            Action = action, OrderId = input.OrderId, RequestId = input.RequestId, Item = input.Item,
            Quantity = input.Quantity, Price = input.Price, Cursor = input.Cursor
        }, stop);
        return new { result.Orders, result.Currency, result.Cursor };
    }
}
