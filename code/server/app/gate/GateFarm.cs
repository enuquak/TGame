using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateFarm
{
    Task<FarmResult> UseFarmAsync(GateSceneCall scene, FarmCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateFarm
{
    public async Task<FarmResult> UseFarmAsync(GateSceneCall scene, FarmCommand command, CancellationToken stop)
    {
        var result = await CallAsync<FarmResult>(scene.Destination.SceneHost, new UseSceneFarm
        {
            Control = Control(Get(scene.SessionId), scene.Player), SceneId = scene.Destination.SceneId,
            Version = scene.Destination.Version, Command = command
        }, stop);
        var owner = scene.Destination.YardOwner ?? scene.Player.BaseId;
        if (result.BaseId != owner || result.SceneId != scene.Destination.SceneId || result.Version != scene.Destination.Version)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "Mismatched farm receipt."));
        }
        return result;
    }
}

internal sealed partial class GateMainSession
{
    private sealed record FarmInput(string Action, string Version, string RequestId = "", int Plot = 0,
        string Crop = "", int Quantity = 0, long ExpectedRevision = 0);

    private async Task<object> FarmAsync(GateWire.Request request, GateSceneCall scene, CancellationToken stop)
    {
        var input = request.Read<FarmInput>();
        var combatAction = input.Action is "read-meals" or "eat";
        var destination = scene.Destination;
        var validPlace = combatAction
            ? destination.Kind == SceneKind.Dungeon && destination.YardOwner == null
            : destination.FarmPoint != null || destination.YardOwner != null;
        if (backend is not IGateFarm farm || !validPlace || input.Version != scene.Destination.Version)
        {
            throw GateWire.WrongState();
        }
        var operation = input.Action switch
        {
            "build-coop" => FarmOperation.BuildCoop,
            "feed-chicken" => FarmOperation.FeedChicken,
            "collect-egg" => FarmOperation.CollectEgg,
            "cook" => FarmOperation.Cook,
            "eat" => FarmOperation.Eat,
            "read-meals" => FarmOperation.ReadMeals,
            "read" => FarmOperation.Read,
            "claim" => FarmOperation.Claim,
            "plant" => FarmOperation.Plant,
            "water" => FarmOperation.Water,
            "harvest" => FarmOperation.Harvest,
            "buy" => FarmOperation.Buy,
            "ship" => FarmOperation.Ship,
            "put-jar" => FarmOperation.JarStart,
            "collect-jar" => FarmOperation.JarCollect,
            "ship-jar" => FarmOperation.JarShip,
            "light-furnace" => FarmOperation.LightFurnace,
            "collect-bar" => FarmOperation.CollectBar,
            "forge-pickaxe" => FarmOperation.ForgePickaxe,
            "install-sprinkler" => FarmOperation.InstallSprinkler,
            _ => throw GateWire.Invalid()
        };
        if (operation is not (FarmOperation.Read or FarmOperation.ReadMeals))
        {
            GateWire.Required(input.RequestId);
        }
        var result = await farm.UseFarmAsync(scene, new FarmCommand
        {
            Operation = operation, RequestId = input.RequestId, Plot = input.Plot, Crop = input.Crop,
            Quantity = input.Quantity, ExpectedRevision = input.ExpectedRevision
        }, stop);
        if (destination.YardOwner == null || destination.YardOwner == scene.Player.BaseId)
        {
            return result;
        }

        // 公共回执单独选字段，避免序列化器把私有库存字段以默认值发给访客。
        var sprinkler = result.Sprinkler;
        return new
        {
            result.BaseId, result.SceneId, result.Version, result.Revision, result.Day, result.NextDayAt, result.ServerNow,
            result.Calendar, result.RainingToday, result.RainingTomorrow, result.Plots,
            Crops = result.Crops.Select(crop => new { crop.Id, crop.ProduceName, crop.GrowthDays }),
            Sprinkler = sprinkler == null ? null : new { sprinkler.Active, sprinkler.Installed, sprinkler.StartsAt, sprinkler.Plots }
        };
    }
}
