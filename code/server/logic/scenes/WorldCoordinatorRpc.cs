using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// Router 从实际连接填充发送者身份。管理指令和协调器数据指令使用不同的授权条件。
public sealed class WorldCoordinatorRpc(ServerNode node, ServerConfiguration config, ISceneDirectory directory,
    LogicThread logic, SceneInstances scenes, EntityManager entities, WorldCoordinatorWorker worker)
{
    internal static RpcException Stale() => new(new Status(StatusCode.FailedPrecondition, "Stale world coordinator identity or epoch."));

    public async Task<CoordinatorReply> ManageAsync(string world, string? entry, long epoch, string? target, CancellationToken stop)
    {
        var definition = Definition(world);
        var location = await directory.ResolveAsync(definition, stop) ?? throw Stale();
        var call = new CoordinatorCall { World = world, SceneId = location.SceneId, EntryId = entry ?? location.EntryId, Epoch = epoch };
        if (target == null)
        {
            call.Status = true;
        }
        else
        {
            if (entry == null || epoch < 1)
            {
                throw Stale();
            }
            call.MoveTo = target;
        }
        return await SendAsync(definition.Host, 0, call, stop);
    }

    internal Task<CoordinatorReply> SendAsync(string destination, long generation, CoordinatorCall call, CancellationToken stop)
    {
        var router = node.ConnectedPeers(ProcessType.RouterSvr).MinBy(peer => peer.Name, StringComparer.Ordinal)
            ?? throw new RpcException(new Status(StatusCode.Unavailable, "No connected Router."));
        return node.CallMemberAsync<CoordinatorReply>(router, new RouteCoordinator
        {
            Destination = destination, Generation = generation, Call = call
        }, stop);
    }

    internal void Bind()
    {
        if (node.Type == ProcessType.RouterSvr)
        {
            node.Methods.Bind<RouteCoordinator, CoordinatorReply>(async (peer, request, stop) =>
            {
                Authorize(peer, request.Destination, request.Call);
                var target = node.ConnectedPeers(ProcessType.SceneSvr).FirstOrDefault(p => p.Name == request.Destination);
                if (target == null || (request.Generation != 0 && target.Generation != request.Generation))
                {
                    throw new RpcException(new Status(StatusCode.Unavailable, "Coordinator host generation unavailable."));
                }
                var reply = await node.CallMemberAsync<CoordinatorReply>(target, new DeliverCoordinator
                {
                    Source = peer.Name, Generation = peer.Generation, Call = request.Call
                }, stop);
                if (request.Call.HasProbe)
                {
                    reply.Generation = target.Generation;
                }
                return reply;
            });
            return;
        }
        node.Methods.Bind<DeliverCoordinator, CoordinatorReply>(async (peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.RouterSvr);
            var call = request.Call;
            var definition = Authorize(new PeerIdentity(request.Source, request.Generation), node.Name, call);
            var location = await directory.ResolveAsync(definition, stop);
            if (location?.SceneId != call.SceneId || location.EntryId != call.EntryId)
            {
                throw Stale();
            }
            return await PeerRpcMethods.InvokeOnLogicAsync(logic, async () =>
            {
                if (call.HasMoveTo || call.HasStatus)
                {
                    if (scenes.Find(call.SceneId)?.Entry is not SceneSinglePoint point ||
                        point.Id != call.EntryId || point.Coordinator == null)
                    {
                        throw Stale();
                    }
                    return await entities.InvokeHandlerAsync(point, token => point.Coordinator.ManageAsync(call, token), stop);
                }
                return await worker.ApplyAsync(call, request.Generation, stop);
            }, stop);
        });
    }

    private SceneDefinition Definition(string name)
    {
        if (!config.Scenes.TryGetValue(name, out var scene) || scene.Kind != SceneKind.World)
        {
            throw Stale();
        }
        return scene;
    }

    private SceneDefinition Authorize(PeerIdentity source, string destination, CoordinatorCall? call)
    {
        if (call == null || !IdText.IsValid(call.SceneId) || !IdText.IsValid(call.EntryId))
        {
            throw Stale();
        }
        var definition = Definition(call.World);
        if (call.HasMoveTo || call.HasStatus)
        {
            LoginAccounts.RequirePeer(source, ProcessType.GMSvr);
            if (destination != definition.Host || (call.HasMoveTo && !IsScene(call.MoveTo)))
            {
                throw Stale();
            }
        }
        else if (source.Name != definition.Host || destination == definition.Host || !IsScene(destination))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Only the world anchor may control the remote activation."));
        }
        return definition;
    }

    private static bool IsScene(string name) => ServerProcess.TryParse(name, out var process) && process.Type == ProcessType.SceneSvr;
}
