using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    internal void BindYardHelp(ServerNode node, EntityMethods methods, ServerConfiguration config, TimeProvider clock)
    {
        methods.BindRequest<Player, FriendYardCommand, FarmResult>((visitor, request, stop) =>
        {
            if (request.Visitor != visitor.Id)
            {
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "拜访人和受控角色不匹配。");
            }
            return node.CallPeerAsync<FarmResult>(FriendStorage(node), request, stop);
        });

        node.Methods.Bind<ApplyYardHelp, FarmResult>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.DBMgrSvr);
            var visit = request.Visit ?? throw AccountDirectory.Error(StatusCode.InvalidArgument, "缺少拜访信息。");
            return WithAssignedPlayerAsync(visit.Owner, owner => owner.ApplyYardHelpAsync(visit, config, clock, stop), stop);
        }, queueOnReceive: true);
    }
}

public sealed partial class Player
{
    internal async Task<FarmResult> ApplyYardHelpAsync(FriendYardCommand visit, ServerConfiguration config,
        TimeProvider clock, CancellationToken stop)
    {
        RequireOwner(visit.Owner);
        if (!IdText.IsValid(visit.Visitor) || visit.Visitor == Id ||
            visit.Command?.Operation is not (FarmOperation.Read or FarmOperation.Water))
        {
            throw FarmError(StatusCode.PermissionDenied, "客人只能查看田地和浇水。");
        }

        var command = visit.Command;
        if (command.Operation == FarmOperation.Water)
        {
            var farm = config.Farm ?? throw FarmError(StatusCode.FailedPrecondition, "本服未开放菜圃。");
            ValidateFarmCommand(command, farm);
            command = command.Clone();
            var key = Encoding.UTF8.GetBytes(visit.Visitor + "/" + command.RequestId);
            command.RequestId = "guest/" + Convert.ToHexString(SHA256.HashData(key));
        }

        var state = await ApplyFarmAsync(new ApplyFarmCommand { BaseId = Id, Command = command }, config, clock, stop);
        // 只复制田地画面所需的字段。主人的钱包、种子、收成、配方和工坊库存留在私有回执。
        var result = new FarmResult
        {
            BaseId = Id, Day = state.Day, NextDayAt = state.NextDayAt, Revision = state.Revision, Calendar = state.Calendar,
            ServerNow = state.ServerNow, RainingToday = state.RainingToday, RainingTomorrow = state.RainingTomorrow
        };
        result.Plots.Add(state.Plots);
        foreach (var crop in state.Crops)
        {
            result.Crops.Add(new FarmCropView
            {
                Id = crop.Id, ProduceName = crop.ProduceName, SeedName = crop.SeedName, GrowthDays = crop.GrowthDays
            });
        }
        if (state.Sprinkler is { } sprinkler)
        {
            result.Sprinkler = new SprinklerView
            {
                Installed = sprinkler.Installed, Active = sprinkler.Active, StartsAt = sprinkler.StartsAt
            };
            result.Sprinkler.Plots.Add(sprinkler.Plots);
        }
        return result;
    }
}
