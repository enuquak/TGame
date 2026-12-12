using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private void BindHarvestFair(PeerRpcMethods methods)
    {
        methods.Bind<VisitHarvestFair, FairResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            return PeerRpcMethods.InvokeOnLogicAsync(logic, async () =>
            {
                var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
                if (configuration.Farm is not { Fair: not null } farm ||
                    point.Scene.Kind != SceneKind.World ||
                    point.Properties.DefinitionName != farm.Scene)
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "当前没有丰收集市。"));
                }
                RequireReach(actor, farm.Point, point.Scene.Space.InteractionRadius);
                var result = await routes.CallAsync<FairResult>(actor.BaseId, new PlayerFairCommand
                {
                    Owner = actor.BaseId, Command = request.Command
                }, stop);
                RequireVisit(peer, request.Control, request.SceneId, request.Version);
                if (result.Owner != actor.BaseId)
                {
                    throw new RpcException(new Status(StatusCode.DataLoss, "集市回执与角色不符。"));
                }
                result.Version = request.Version;
                return result;
            }, stop);
        });
    }
}
