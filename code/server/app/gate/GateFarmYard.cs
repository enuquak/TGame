using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateFarmYard
{
    Task<GateDestination> EnterYardAsync(GateSceneCall current, string owner, string requestId, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateFarmYard
{
    public Task<GateDestination> EnterYardAsync(GateSceneCall current, string owner, string requestId, CancellationToken stop)
    {
        var yard = configuration.FarmYard;
        if (yard == null || current.Destination.FarmPoint == null)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "当前场景没有小院入口。"));
        }
        var request = new PlayerSceneRequest
        {
            EnterDungeon = new EnterDungeon
            {
                Dungeon = yard.Name, Version = current.Destination.Version, RequestId = requestId, YardOwner = owner
            }
        };
        return EnterAsync(Get(current.SessionId), current.Player, request, yard, stop);
    }
}
