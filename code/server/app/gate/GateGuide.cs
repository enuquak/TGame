using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateGuide
{
    Task<GuideGiftResult> GuideAsync(GateSceneCall scene, string target, GuideCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateGuide
{
    public Task<GuideGiftResult> GuideAsync(GateSceneCall scene, string target, GuideCommand command, CancellationToken stop) =>
        CallAsync<GuideGiftResult>(scene.Destination.SceneHost, new VisitGuide
        {
            Control = Control(Get(scene.SessionId), scene.Player), SceneId = scene.Destination.SceneId,
            Version = scene.Destination.Version, Target = target, Command = command
        }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record GuideInput(string Action, string Version, string Target, string Item = "", long Day = 0, string RequestId = "");

    private async Task<GuideGiftResult> GuideAsync(GateWire.Request request, GateSceneCall scene, CancellationToken stop)
    {
        var input = request.Read<GuideInput>();
        if (backend is not IGateGuide guide || scene.Destination.Kind != SceneKind.World || scene.Destination.Version != input.Version)
        {
            throw GateWire.WrongState();
        }
        var action = input.Action switch
        {
            "read" => GuideAction.Read, "give" => GuideAction.Give, "claim" => GuideAction.Claim,
            "accept-order" => GuideAction.AcceptOrder,
            "deliver-order" => GuideAction.DeliverOrder,
            _ => throw GateWire.Invalid()
        };
        return await guide.GuideAsync(scene, GateWire.Required(input.Target), new GuideCommand
        {
            Action = action, Item = input.Item, Day = input.Day, RequestId = input.RequestId
        }, stop);
    }
}
