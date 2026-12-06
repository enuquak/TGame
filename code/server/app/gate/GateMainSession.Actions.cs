using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Gate;

internal sealed partial class GateMainSession
{
    private sealed record ReadPanel;
    private sealed record TargetAction(string TargetId, string Version, string RequestId, FishingAction Fishing = FishingAction.None);

    private static TargetAction ReadTarget(GateWire.Request request, GateSceneCall scene)
    {
        var target = request.Read<TargetAction>();
        GateWire.Required(target.RequestId);
        if (!IdText.IsValid(target.TargetId) ||
            !Enum.IsDefined(target.Fishing) ||
            (target.Fishing != FishingAction.None && request.Op != GateOperation.Interact))
        {
            throw GateWire.Invalid();
        }

        if (target.Version != scene.Destination.Version)
        {
            throw GateWire.WrongState();
        }

        return target;
    }

    private IGatePlayerActions Actions => backend as IGatePlayerActions ??
        throw new RpcException(new Status(StatusCode.Unimplemented, "Player actions unavailable."));
}
