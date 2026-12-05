using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed partial class GateMainSession
{
    private sealed record ReadPanel;
    private sealed record TargetAction(string TargetId, string Version, string RequestId);

    private static TargetAction ReadTarget(GateWire.Request request, GateSceneCall scene)
    {
        var target = request.Read<TargetAction>();
        GateWire.Required(target.RequestId);
        if (!IdText.IsValid(target.TargetId))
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
