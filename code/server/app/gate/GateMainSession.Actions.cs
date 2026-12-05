using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed partial class GateMainSession
{
    private sealed record ReadPanel;
    private IGatePlayerActions Actions => backend as IGatePlayerActions ??
        throw new RpcException(new Status(StatusCode.Unimplemented, "Player actions unavailable."));
}
