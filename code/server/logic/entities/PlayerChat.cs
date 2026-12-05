using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    private void BindChat(ServerNode node, IEntityCalls routes)
    {
        node.Methods.Bind<GateChat, ChatPage>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, async id =>
            {
                var owner = owners[id];
                var cmd = request.Command ?? throw AccountDirectory.Error(StatusCode.InvalidArgument, "Missing chat command.");
                var query = new StoreChat { Sender = id, SenderName = owner.DisplayName, Command = cmd };
                if (cmd.Channel == ChatChannel.Scene)
                {
                    // 角色锁覆盖入场和本次请求；回执丢失时还须向实际 Soul 核实当前版本。
                    var admission = owner.Admission;
                    if (admission == null)
                    {
                        throw AccountDirectory.Error(StatusCode.FailedPrecondition, "No confirmed scene.");
                    }

                    var location = await routes.CallAsync<SoulLocation>(owner.Control.SoulId, new GetSoulLocation(), stop);
                    if (location.SceneId != admission.SceneId ||
                        location.EntryId != admission.EntryId ||
                        location.Version != admission.Version)
                    {
                        throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Scene admission has changed.");
                    }
                    query.SceneId = location.SceneId;
                    query.SceneName = admission.SceneName;
                }

                var db = node.ConnectedPeers(ProcessType.DBMgrSvr).MinBy(candidate => candidate.Name, StringComparer.Ordinal)
                    ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Chat storage is offline.");
                return await node.CallMemberAsync<ChatPage>(db, query, stop);
            }, stop), queueOnReceive: true);
    }
}
