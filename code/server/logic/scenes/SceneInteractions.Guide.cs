using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private void BindGuide(PeerRpcMethods methods)
    {
        methods.Bind<VisitGuide, GuideGiftResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            return PeerRpcMethods.InvokeOnLogicAsync(logic, async () =>
            {
                var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
                var scene = point.Scene;
                if (configuration.Farm is not { Guide: { } guide } farm ||
                    point.Properties.DefinitionName != farm.Scene ||
                    scene.FindMember(request.Target) is not SceneNpc npc ||
                    npc.Spawn.Key != guide.Npc ||
                    !scene.VisibleTo(actor.Id).Contains(npc))
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "当前目标无法赠礼。"));
                }
                RequireReach(actor, new GridCell(npc.X, npc.Y), scene.Space.InteractionRadius);
                var reply = await routes.CallAsync<GuideGiftResult>(actor.BaseId,
                    new ApplyGuideGift { Owner = actor.BaseId, Command = request.Command }, stop);
                RequireVisit(peer, request.Control, request.SceneId, request.Version);
                if (reply.Owner != actor.BaseId)
                {
                    throw new RpcException(new Status(StatusCode.DataLoss, "赠礼回执角色不符。"));
                }
                if (reply.Order is { } order)
                {
                    order.X = npc.X;
                    order.Y = npc.Y;
                }
                reply.Version = request.Version;
                return reply;
            }, stop);
        });
    }
}
