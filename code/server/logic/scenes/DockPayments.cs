using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class DockPayments(ServerNode node, ServerConfiguration config, ISceneDirectory directory)
{
    private const int MaxRequestIdLength = 128;

    internal static bool IsBaseHost(string host) =>
        ServerProcess.TryParse(host, out var process) && process.Type == ProcessType.BaseSvr;

    internal static void ValidateCommand(DockCommand? cmd, DockOptions dock)
    {
        if (cmd == null ||
            string.IsNullOrWhiteSpace(cmd.RequestId) ||
            cmd.RequestId.Length > MaxRequestIdLength ||
            cmd.Quantity < 1 ||
            !dock.Materials.ContainsKey(cmd.ItemId))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "请指定请求号、码头所需物料及正数数量。");
        }
    }

    internal Task<DockDebitReceipt> SendAsync(DockDebit debit, CancellationToken stop)
    {
        var router = node.ConnectedPeers(ProcessType.RouterSvr).MinBy(peer => peer.Name, StringComparer.Ordinal)
            ?? throw AccountDirectory.Error(StatusCode.Unavailable, "码头结算路由暂不可用。");
        return node.CallMemberAsync<DockDebitReceipt>(router, debit, stop);
    }

    internal void BindRouter()
    {
        node.Methods.Bind<DockDebit, DockDebitReceipt>(async (peer, debit, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.SceneSvr);
            var dock = config.Dock!;
            var world = config.Scenes[dock.Scene];
            if (peer.Name != world.Host)
            {
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "只有码头所在世界的入口宿主可以扣包。");
            }
            ValidateCommand(debit.Command, dock);
            if (!IdText.IsValid(debit.BaseId) ||
                !IdText.IsValid(debit.BoardId) ||
                !IdText.IsValid(debit.EntryId) ||
                !IdText.IsValid(debit.SceneId) ||
                !IsBaseHost(debit.BaseHost))
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "码头结算身份无效。");
            }
            var live = await directory.ResolveAsync(world, stop);
            if (live?.SceneId != debit.SceneId || live.EntryId != debit.EntryId)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "码头场景已更换。");
            }
            return await node.CallPeerAsync<DockDebitReceipt>(debit.BaseHost, debit, stop);
        });
    }
}
