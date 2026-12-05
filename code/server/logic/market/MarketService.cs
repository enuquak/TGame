using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed class MarketService(MongoAccountStore orders, ServerConfiguration config, ServerNode node)
{
    private readonly MarketExchange exchange = new(orders, config, (host, move, stop) =>
        node.CallPeerAsync<MarketAck>(host, move, stop));

    internal void Bind()
    {
        node.Methods.Bind<StoredMarket, MarketResult>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            if (!IdText.IsValid(request.Owner) || request.Command == null)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Expected authenticated market owner.");
            }
            return exchange.ExecuteAsync(request.Owner, peer.Name, request.Command, stop);
        });
    }

    internal async Task RecoverAsync(CancellationToken stop)
    {
        await node.FirstLinks.WaitAsync(stop);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.MarketRecoverySeconds));
        var cursor = "";
        while (await timer.WaitForNextTickAsync(stop))
        {
            // 多个 DBMgr 可同时恢复同一单，资产回执及订单版本使各步可重复执行。
            try
            {
                var pending = await orders.PageAsync(MarketAction.Pending, "", cursor, 30, stop);
                foreach (var row in pending)
                {
                    cursor = row.Order.Id;
                    try
                    {
                        await exchange.ResumeAsync(row, stop);
                    }
                    catch (RpcException) when (!stop.IsCancellationRequested)
                    {
                        // 角色所在 Base 或持久层暂不可用。保留阶段并继续处理下一单。
                    }
                }
                if (pending.Count < 30)
                {
                    cursor = "";
                }
            }
            catch (RpcException) when (!stop.IsCancellationRequested)
            {
                // Mongo 恢复后从同一游标继续。
            }
        }
    }
}

public sealed partial class PlayerService
{
    private void BindMarket(ServerNode node)
    {
        node.Methods.Bind<GateMarket, MarketResult>(async (peer, request, stop) =>
        {
            // 先在角色锁内确认会话，再释放锁。DBMgr 的扣款/交货回调需要重新获得同一锁。
            var owner = await ReadOwnedAsync(peer, request.Control, Task.FromResult, stop);
            var db = node.ConnectedPeers(ProcessType.DBMgrSvr).MinBy(candidate => candidate.Name, StringComparer.Ordinal)
                ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Market storage is offline.");
            return await node.CallPeerAsync<MarketResult>(db.Name, new StoredMarket { Owner = owner, Command = request.Command }, stop);
        });
    }
}
