using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private void BindDock(PeerRpcMethods methods)
    {
        methods.Bind<UseSceneDock, DockResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            return PeerRpcMethods.InvokeOnLogicAsync(logic, () => UseDockAsync(peer, request, stop), stop);
        });
    }

    private async Task<DockResult> UseDockAsync(PeerIdentity peer, UseSceneDock request, CancellationToken stop)
    {
        var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
        var dock = point.DockOptions ?? throw AccountDirectory.Error(StatusCode.FailedPrecondition, "本场景没有码头收集板。");
        RequireReach(actor, dock.Board, point.Scene.Space.InteractionRadius);

        var cmd = request.Command;
        if (cmd != null && (cmd.RequestId.Length != 0 || cmd.ItemId.Length != 0 || cmd.Quantity != 0))
        {
            await point.ContributeDockAsync(actor, cmd, stop);
            // 款项确认属于原先的预留；回给浏览器的结果还须属于原会话、原入口。
            var current = RequireVisit(peer, request.Control, request.SceneId, request.Version);
            if (current.Point != point)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "码头场景入口已更换。");
            }
            RequireReach(current.Actor, dock.Board, point.Scene.Space.InteractionRadius);
        }

        var result = new DockResult
        {
            BaseId = actor.BaseId, SceneId = point.Scene.Id, Version = request.Version,
            RequestId = cmd?.RequestId ?? "", Stage = point.DockStage, Revision = point.DockRevision
        };
        foreach (var (item, count) in dock.Materials)
        {
            result.Materials.Add(new DockMaterial
            {
                ItemId = item, Name = configuration.Items[item], Required = count, Delivered = point.DeliveredDockItem(item)
            });
        }
        return result;
    }
}
