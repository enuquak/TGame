using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private void BindFarm(PeerRpcMethods methods)
    {
        methods.Bind<UseSceneFarm, FarmResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            if (request.Command == null)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing farm command."));
            }
            return logic.InvokeAsync(() => UseFarmAsync(peer, request, stop), stop);
        });
    }

    private async Task<FarmResult> UseFarmAsync(PeerIdentity peer, UseSceneFarm request, CancellationToken stop)
    {
        var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
        if (request.Command.Operation is FarmOperation.ReadMeals or FarmOperation.Eat)
        {
            return await UseCombatMealAsync(peer, request, actor, point, stop);
        }
        if (configuration.Farm is not { } farm || point.Scene.Kind != SceneKind.World || point.Properties.DefinitionName != farm.Scene)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No farm in this scene."));
        }
        RequireReach(actor, farm.Point, point.Scene.Space.InteractionRadius);

        // 私人田产始终按已受控角色路由，菜圃坐标不创建场景居民。
        var result = await routes.CallAsync<FarmResult>(actor.BaseId,
            new ApplyFarmCommand { BaseId = actor.BaseId, Command = request.Command }, stop);
        if (result.BaseId != actor.BaseId)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "Mismatched farm owner."));
        }

        // Base 调用可能跨越断线或切场，旧会话不能取得私有快照。
        RequireVisit(peer, request.Control, request.SceneId, request.Version);
        result.SceneId = request.SceneId;
        result.Version = request.Version;
        return result;
    }
}
