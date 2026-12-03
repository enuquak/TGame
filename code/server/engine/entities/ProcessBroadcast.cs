using Google.Protobuf;
using Any = Google.Protobuf.WellKnownTypes.Any;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class ProcessBroadcast(ServerNode node, ProcessSinglePoints points, EntityDispatcher dispatcher, GameLog log)
{
    public void Bind()
    {
        if (node.Type == ProcessType.RouterSvr)
        {
            node.Methods.BindNotice<BroadcastToProcessType>((peer, message, stop) =>
            {
                if (ServerProcess.Parse(peer.Name).Type == ProcessType.RouterSvr)
                {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Only one router may fan out a broadcast."));
                }

                return FanOutAsync(message, stop);
            });
            return;
        }

        node.Methods.BindNotice<DeliverProcessNotice>((peer, message, stop) =>
        {
            if (ServerProcess.Parse(peer.Name).Type != ProcessType.RouterSvr)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "A process broadcast must come from its router."));
            }

            RequireNotice(message.Notice);
            var target = points.Current;
            return target is null ? Task.CompletedTask : dispatcher.DispatchNoticeAsync(target.Id, message.Notice, stop);
        });
    }

    public Task SendAsync(ProcessType target, IMessage notice, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(target))
        {
            throw new ArgumentOutOfRangeException(nameof(target));
        }

        var message = new BroadcastToProcessType { ProcessType = target.ToString(), Notice = Any.Pack(notice) };
        if (node.Type == ProcessType.RouterSvr)
        {
            return FanOutAsync(message, stop);
        }

        return node.SendNoticeAsync(node.SelectRouter(), message, stop);
    }

    private async Task FanOutAsync(BroadcastToProcessType message, CancellationToken stop)
    {
        RequireNotice(message.Notice);
        var type = ServerProcess.ParseType(message.ProcessType);
        var targets = node.ConnectedPeers(type);
        var delivery = new DeliverProcessNotice { Notice = message.Notice };
        await Task.WhenAll(targets.Select(SendOneAsync));

        async Task SendOneAsync(PeerIdentity peer)
        {
            try
            {
                await node.SendNoticeAsync(peer, delivery, stop);
            }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                log.Error(ServerLogEvents.BroadcastDeliveryFailed, node.Role, peer: peer.Name, detail: error.Message);
            }
        }
    }

    private static void RequireNotice(Any? notice)
    {
        if (notice is null || string.IsNullOrEmpty(Any.GetTypeName(notice.TypeUrl)))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A typed process notification is required."));
        }
    }
}
