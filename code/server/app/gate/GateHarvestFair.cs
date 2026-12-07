using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateHarvestFair
{
    Task<FairResult> FairAsync(GateSceneCall scene, FairCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateHarvestFair
{
    public Task<FairResult> FairAsync(GateSceneCall scene, FairCommand command, CancellationToken stop) =>
        CallAsync<FairResult>(scene.Destination.SceneHost, new VisitHarvestFair
        {
            Control = Control(Get(scene.SessionId), scene.Player), SceneId = scene.Destination.SceneId,
            Version = scene.Destination.Version, Command = command
        }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record FairInput(string Version, string Action, string Target = "", long Day = 0, string Item = "",
        string RequestId = "", long? History = null);

    private Task<FairResult> HarvestFairAsync(GateWire.Request request, GateSceneCall scene, CancellationToken stop)
    {
        var input = request.Read<FairInput>();
        if (backend is not IGateHarvestFair fair || input.Version != scene.Destination.Version || scene.Destination.FarmPoint == null)
        {
            throw GateWire.WrongState();
        }
        var cmd = new FairCommand { Action = input.Action, Day = input.Day, Item = input.Item, RequestId = input.RequestId };
        if (input.History.HasValue)
        {
            cmd.History = input.History.Value;
        }
        return fair.FairAsync(scene, cmd, stop);
    }
}
