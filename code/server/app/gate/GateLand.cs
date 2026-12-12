using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateLand
{
    Task<LandView> UseLandAsync(GateSceneCall scene, LandCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateLand
{
    public Task<LandView> UseLandAsync(GateSceneCall scene, LandCommand command, CancellationToken stop) =>
        CallAsync<LandView>(scene.Destination.SceneHost, new UseLand
        {
            Control = Control(Get(scene.SessionId), scene.Player), SceneId = scene.Destination.SceneId,
            Version = scene.Destination.Version, Command = command
        }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record LandInput(string Version, LandAction Action, int X = 0, int Y = 0,
        long Revision = 0, string RequestId = "", string Crop = "", string Member = "");

    private Task<LandView> LandAsync(GateWire.Request request, GateSceneCall scene, CancellationToken stop)
    {
        var input = request.Read<LandInput>();
        if (backend is not IGateLand land || input.Version != scene.Destination.Version || scene.Destination.YardOwner == null)
        {
            throw GateWire.WrongState();
        }
        return land.UseLandAsync(scene, new LandCommand
        {
            Action = input.Action, X = input.X, Y = input.Y, Revision = input.Revision,
            RequestId = input.RequestId, Crop = input.Crop, Member = input.Member
        }, stop);
    }
}
