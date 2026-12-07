using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateDock
{
    Task<DockResult> UseDockAsync(GateSceneCall scene, DockCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateDock
{
    public async Task<DockResult> UseDockAsync(GateSceneCall scene, DockCommand command, CancellationToken stop)
    {
        var result = await CallAsync<DockResult>(scene.Destination.SceneHost, new UseSceneDock
        {
            Control = Control(Get(scene.SessionId), scene.Player), SceneId = scene.Destination.SceneId,
            Version = scene.Destination.Version, Command = command
        }, stop);
        if (result.BaseId != scene.Player.BaseId ||
            result.SceneId != scene.Destination.SceneId ||
            result.Version != scene.Destination.Version ||
            result.RequestId != command.RequestId)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "Mismatched dock receipt."));
        }
        return result;
    }
}

internal sealed partial class GateMainSession
{
    private sealed record DockInput(string Action, string Version, string RequestId = "", string ItemId = "", int Quantity = 0);

    private Task<DockResult> DockAsync(GateWire.Request request, GateSceneCall scene, CancellationToken stop)
    {
        var input = request.Read<DockInput>();
        if (backend is not IGateDock dock || scene.Destination.Kind != SceneKind.World || input.Version != scene.Destination.Version)
        {
            throw GateWire.WrongState();
        }

        var command = new DockCommand();
        switch (input.Action)
        {
            case "read" when input.RequestId == "" && input.ItemId == "" && input.Quantity == 0:
                break;
            case "give" when input.Quantity > 0:
                GateWire.Required(input.ItemId);
                GateWire.Required(input.RequestId);
                command.ItemId = input.ItemId;
                command.RequestId = input.RequestId;
                command.Quantity = input.Quantity;
                break;
            default:
                throw GateWire.Invalid();
        }
        return dock.UseDockAsync(scene, command, stop);
    }
}
