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
        if (point.Yard is { } yard)
        {
            if (point.Properties.ChallengeOwner != actor.BaseId)
            {
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "小院只能由主人操作。");
            }
            var cmd = request.Command;
            if (cmd.Operation is FarmOperation.Plant or FarmOperation.Water or FarmOperation.Harvest)
            {
                if (cmd.Plot < 1 || cmd.Plot > yard.Plots.Count)
                {
                    throw AccountDirectory.Error(StatusCode.InvalidArgument, "没有这块田。");
                }
                RequireReach(actor, yard.Plots[cmd.Plot - 1], point.Scene.Space.InteractionRadius);
            }
            else if (cmd.Operation is not (FarmOperation.Read or FarmOperation.Claim))
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "请到菜圃工坊办理。");
            }
        }
        else if (configuration.Farm is { } farm && point.Scene.Kind == SceneKind.World && point.Properties.DefinitionName == farm.Scene)
        {
            RequireReach(actor, farm.Point, point.Scene.Space.InteractionRadius);
        }
        else
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No farm in this scene."));
        }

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
