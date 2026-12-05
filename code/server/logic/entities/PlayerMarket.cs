using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    internal async Task<MarketAck> ApplyMarketAsync(MarketAsset move, CancellationToken stop)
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
            properties.Inventory.TryGetValue(move.Item, out var before);
            if (move.Delta > 0 && before > long.MaxValue - move.Delta)
            {
                throw AccountDirectory.Error(StatusCode.OutOfRange, "Inventory capacity exceeded.");
            }
            // 余额不足也记录回执，旧扣款重试不能在充值后意外成功。
            ack = new MarketAck { Item = move.Item, Delta = move.Delta, Applied = before + move.Delta >= 0 };
            if (ack.Applied)
            {
                properties.Inventory[move.Item] = before + move.Delta;
            }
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
    internal void BindMarketAssets(ServerNode node)
    {
        node.Methods.Bind<MarketAsset, MarketAck>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.DBMgrSvr);
            return WithPlayerAsync(request.Owner, async () =>
            {
                var player = await OpenAssignedAsync(request.Owner, false, stop);
                try
                {
                    return await player.ApplyMarketAsync(request, stop);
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
