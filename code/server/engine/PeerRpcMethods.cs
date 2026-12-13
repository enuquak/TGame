using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

// 占号临时节点的创建事务 ID（czxid）可区分同名进程的不同启动。
public sealed record PeerIdentity(ServerProcess Process, long ZkNodeCreationId)
{
    public string Name => Process.Name;
}

public sealed class PeerRpcMethods
{
    private readonly ConcurrentDictionary<string, Func<PeerIdentity, Any, CancellationToken, Task<Any>>> handlers = new();

    public void Bind<TRequest, TReply>(Func<PeerIdentity, TRequest, CancellationToken, Task<TReply>> handle)
        where TRequest : IMessage<TRequest>, new()
        where TReply : IMessage<TReply>
    {
        var name = new TRequest().Descriptor.FullName;
        if (!handlers.TryAdd(name, Dispatch))
        {
            throw new InvalidOperationException($"Duplicate process RPC handler for {name}.");
        }

        async Task<Any> Dispatch(PeerIdentity peer, Any payload, CancellationToken stop)
        {
            var reply = await handle(peer, payload.Unpack<TRequest>(), stop);
            return Any.Pack(reply);
        }
    }

    internal async Task<RpcReply> DispatchAsync(PeerIdentity peer, RpcRequest request, CancellationToken stop)
    {
        PeerLink.ValidateEnvelope(request.RequestId, request.Payload);
        var reply = new RpcReply { RequestId = request.RequestId };
        var name = Any.GetTypeName(request.Payload.TypeUrl);
        if (!handlers.TryGetValue(name, out var handler))
        {
            reply.Error = Error(StatusCode.Unimplemented, $"Unknown process RPC {name}.");
            return reply;
        }

        try
        {
            reply.Payload = await handler(peer, request.Payload, stop);
        }
        catch (RpcException error)
        {
            reply.Error = Error(error.StatusCode, error.Status.Detail);
        }
        catch (InvalidProtocolBufferException error)
        {
            reply.Error = Error(StatusCode.InvalidArgument, error.Message);
        }
        catch (OperationCanceledException)
        {
            reply.Error = Error(StatusCode.Cancelled, "Request cancelled.");
        }
        catch (TimeoutException)
        {
            reply.Error = Error(StatusCode.DeadlineExceeded, "Request timed out.");
        }
        catch (IOException error)
        {
            reply.Error = Error(StatusCode.Unavailable, error.Message);
        }
        catch (Exception error)
        {
            reply.Error = Error(StatusCode.Internal, error.Message);
        }

        return reply;
    }

    private static RpcError Error(StatusCode status, string detail) =>
        new() { StatusCode = (int)status, Detail = detail };
}
