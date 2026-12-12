using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private void BindFarm(PeerRpcMethods methods)
    {
        methods.Bind<UseLand, LandView>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            return PeerRpcMethods.InvokeOnLogicAsync(logic, () => UseLandAsync(peer, request, stop), stop);
        });

        methods.Bind<UseSceneFarm, FarmResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            if (request.Command == null)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing farm command."));
            }
            return PeerRpcMethods.InvokeOnLogicAsync(logic, () => UseFarmAsync(peer, request, stop), stop);
        });
    }

    private async Task<LandView> UseLandAsync(PeerIdentity peer, UseLand request, CancellationToken stop)
    {
        var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
        var cmd = request.Command;
        if (point.Yard == null || cmd == null)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "请先进入小院。");
        }
        if (cmd.Action is not (LandAction.Inspect or LandAction.AddMember or LandAction.RemoveMember))
        {
            RequireReach(actor, new GridCell(cmd.X, cmd.Y), point.Scene.Space.InteractionRadius);
        }

        var owner = point.Properties.ChallengeOwner;
        var result = await routes.CallAsync<LandView>(actor.BaseId, new ChangeLand
        {
            Actor = actor.BaseId, Owner = owner, Command = cmd
        }, stop);
        RequireVisit(peer, request.Control, request.SceneId, request.Version);
        if (result.Owner != owner)
        {
            throw AccountDirectory.Error(StatusCode.DataLoss, "土地回执不属于当前小院。");
        }
        return result;
    }

    private async Task<FarmResult> UseFarmAsync(PeerIdentity peer, UseSceneFarm request, CancellationToken stop)
    {
        var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
        if (request.Command.Operation is FarmOperation.ReadMeals or FarmOperation.Eat)
        {
            return await UseCombatMealAsync(peer, request, actor, point, stop);
        }
        var owner = actor.BaseId;
        if (point.Yard is { } yard)
        {
            owner = point.Properties.ChallengeOwner;
            var cmd = request.Command;
            if (owner != actor.BaseId && cmd.Operation is not (FarmOperation.Read or FarmOperation.Water))
            {
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "客人只能查看田地和浇水。");
            }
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

        // 主人来自当前小院，客人来自受控 Soul，两者都不从客户端命令读取。
        IMessage command;
        if (actor.BaseId != owner)
        {
            command = new FriendYardCommand { Visitor = actor.BaseId, Owner = owner, Command = request.Command };
        }
        else
        {
            command = new ApplyFarmCommand { BaseId = owner, Command = request.Command };
        }
        var result = await routes.CallAsync<FarmResult>(actor.BaseId, command, stop);
        if (result.BaseId != owner)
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
