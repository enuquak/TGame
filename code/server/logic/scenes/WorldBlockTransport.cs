using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class WorldBlockTransport(ServerNode node, WorldBlockWorkers workers, ISceneDirectory directory)
{
    public void Bind()
    {
        if (node.Type == ProcessType.RouterSvr)
        {
            node.Methods.Bind<RouteWorldBlock, WorldBlockReply>(async (source, request, stop) =>
            {
                RequireScene(source.Name);
                RequireScene(request.Destination);
                var definition = workers.Definition(request.Call?.Key);
                RequireSource(source.Name, definition, request.Call!);
                var next = node.ConnectedPeers(ProcessType.SceneSvr).SingleOrDefault(peer => peer.Name == request.Destination);
                if (next == null ||
                    (request.Generation == 0 && !request.Call!.HasProbe) ||
                    (request.Generation != 0 && next.Generation != request.Generation))
                {
                    throw WorldBlockWorkers.Error(StatusCode.Unavailable, "World host generation unavailable.");
                }

                var reply = await node.CallMemberAsync<WorldBlockReply>(next, new DeliverWorldBlock
                {
                    Source = source.Name, Generation = source.Generation, Call = request.Call
                }, stop);
                reply.Generation = next.Generation;
                return reply;
            });
        }
        else if (node.Type == ProcessType.SceneSvr)
        {
            node.Methods.Bind<DeliverWorldBlock, WorldBlockReply>(async (router, delivery, stop) =>
            {
                LoginAccounts.RequirePeer(router, ProcessType.RouterSvr);
                var definition = workers.Definition(delivery.Call?.Key);
                RequireScene(delivery.Source);
                RequireSource(delivery.Source, definition, delivery.Call!);
                var call = delivery.Call!;
                bool verifyDirectory = call.Install != null || call.HasProbe || call.Observe != null;
                if (verifyDirectory)
                {
                    var published = await directory.ResolveAsync(definition, stop);
                    if (published?.SceneId != call.Key.SceneId || published.EntryId != call.Key.EntryId)
                    {
                        throw WorldBlockWorkers.Error(StatusCode.FailedPrecondition, "World directory no longer matches.");
                    }
                }
                stop.ThrowIfCancellationRequested();
                return workers.Apply(call, delivery.Source == definition.Host ? delivery.Generation : null, verifyDirectory);
            });
        }
    }

    internal async Task<WorldBlockReply> SendAsync(string host, long generation, WorldBlockCall call, CancellationToken stop)
    {
        var router = node.ConnectedPeers(ProcessType.RouterSvr).OrderBy(peer => peer.Name).FirstOrDefault()
            ?? throw WorldBlockWorkers.Error(StatusCode.Unavailable, "No Router for World block.");
        var reply = await node.CallMemberAsync<WorldBlockReply>(router, new RouteWorldBlock
        {
            Destination = host, Generation = generation, Call = call
        }, stop);
        if (!call.Key.Equals(reply.Key) || reply.Generation <= 0 || (generation != 0 && reply.Generation != generation))
        {
            throw WorldBlockWorkers.Error(StatusCode.Unavailable, "Unexpected World authority receipt.");
        }
        return reply;
    }

    private static void RequireScene(string host)
    {
        if (!ServerProcess.TryParse(host, out var process) || process.Type != ProcessType.SceneSvr)
        {
            throw WorldBlockWorkers.Error(StatusCode.PermissionDenied, "Expected SceneSvr.");
        }
    }

    private static void RequireSource(string source, SceneDefinition definition, WorldBlockCall call)
    {
        if (call.Observe == null && source != definition.Host)
        {
            throw WorldBlockWorkers.Error(StatusCode.PermissionDenied, "Only the world ingress may route writes.");
        }
    }
}
