using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    internal async Task<MarketAck> ApplyMarketAsync(MarketAsset move, CancellationToken stop,
        string? currency = null, TimeProvider? clock = null)
    {
        RequireOwner(move.Owner);
        if (move.Receipt.Length == 0 || move.Item.Length == 0 || move.Delta == 0)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid market transfer.");
        }

        MarketAck ack;
        if (properties.MarketReceipts.TryGetValue(move.Receipt, out var saved))
        {
            ack = MarketAck.Parser.ParseFrom(saved);
            if (ack.Item != move.Item || ack.Delta != move.Delta)
            {
                throw AccountDirectory.Error(StatusCode.AlreadyExists, "Market receipt conflicts with the transfer.");
            }
        }
        else
        {
            ack = new MarketAck { Item = move.Item, Delta = move.Delta };
            if (move.Item == currency && move.Delta < 0)
            {
                long now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
                ack.Applied = SettleFarmShipments(currency, now, move.Delta);
            }
            else
            {
                properties.Inventory.TryGetValue(move.Item, out var before);
                if (move.Delta > 0 && before > long.MaxValue - move.Delta)
                {
                    throw AccountDirectory.Error(StatusCode.OutOfRange, "Inventory capacity exceeded.");
                }
                ack.Applied = before + move.Delta >= 0;
                if (ack.Applied)
                {
                    properties.Inventory[move.Item] = before + move.Delta;
                }
            }
            // 余额不足也记录回执，旧扣款重试不能在充值后意外成功。
            properties.MarketReceipts.Add(move.Receipt, ack.ToByteString());
        }

        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }
        return ack;
    }
}

public sealed partial class PlayerService
{
    internal void BindMarketAssets(ServerNode node, ServerConfiguration config, TimeProvider clock)
    {
        node.Methods.Bind<MarketAsset, MarketAck>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.DBMgrSvr);
            return WithPlayerAsync(request.Owner, async () =>
            {
                var player = await OpenAssignedAsync(request.Owner, false, stop);
                try
                {
                    return await player.ApplyMarketAsync(request, stop, config.MarketCurrency, clock);
                }
                finally
                {
                    if (!owners.ContainsKey(player.Id))
                    {
                        await entities.DestroyAsync(player.Id);
                    }
                }
            }, stop);
        }, queueOnReceive: true);
    }
}
