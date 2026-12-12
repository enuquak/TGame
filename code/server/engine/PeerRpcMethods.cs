using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed record PeerIdentity(string Name, long Generation);

public sealed class PeerRpcMethods
{
    private sealed record Method(Func<PeerIdentity, Any, CancellationToken, Task<Any>> Handle, bool Ordered, bool QueueOnReceive);
    private readonly ConcurrentDictionary<string, Method> handlers = new();
    private readonly ConcurrentDictionary<string, Func<PeerIdentity, Any, CancellationToken, Task>> noticeHandlers = new();
    internal static readonly AsyncLocal<long> CurrentDeadline = new();

    /// <summary>在逻辑线程执行 RPC 处理，嵌套调用沿用上游期限。普通逻辑队列不传递调用方上下文。</summary>
    public static Task<T> InvokeOnLogicAsync<T>(LogicThread logic, Func<Task<T>> work, CancellationToken stop)
    {
        var deadline = CurrentDeadline.Value;
        return logic.InvokeAsync(async () =>
        {
            var previous = CurrentDeadline.Value;
            CurrentDeadline.Value = deadline;
            try
            {
                return await work();
            }
            finally
            {
                CurrentDeadline.Value = previous;
            }
        }, stop);
    }

    internal bool RequiresOrder(Any payload) =>
        handlers.TryGetValue(Any.GetTypeName(payload.TypeUrl), out var method) && method.Ordered;

    internal bool QueuesOnReceive(Any payload) =>
        handlers.TryGetValue(Any.GetTypeName(payload.TypeUrl), out var method) && method.QueueOnReceive;

    public void Bind<TRequest, TReply>(Func<PeerIdentity, TRequest, CancellationToken, Task<TReply>> handle,
        bool ordered = false, bool queueOnReceive = false)
        where TRequest : IMessage<TRequest>, new()
        where TReply : IMessage<TReply>
    {
        var name = new TRequest().Descriptor.FullName;
        if (!handlers.TryAdd(name, new Method(Dispatch, ordered, queueOnReceive)))
        {
            throw new InvalidOperationException($"Duplicate process RPC handler for {name}.");
        }

        async Task<Any> Dispatch(PeerIdentity peer, Any payload, CancellationToken stop)
        {
            var reply = await handle(peer, payload.Unpack<TRequest>(), stop);
            return Any.Pack(reply);
        }
    }

    public void BindNotice<T>(Func<PeerIdentity, T, CancellationToken, Task> handler)
        where T : IMessage<T>, new()
    {
        ArgumentNullException.ThrowIfNull(handler);
        var name = new T().Descriptor.FullName;
        if (!noticeHandlers.TryAdd(name, (peer, payload, stop) => handler(peer, payload.Unpack<T>(), stop)))
        {
            throw new InvalidOperationException($"Duplicate peer notice handler for {name}.");
        }
    }

    internal Task DispatchNoticeAsync(PeerIdentity peer, Any notice, CancellationToken stop)
    {
        var name = Any.GetTypeName(notice.TypeUrl);
        if (!noticeHandlers.TryGetValue(name, out var handler))
        {
            throw new InvalidDataException($"Unknown peer notice type '{name}'.");
        }

        return handler(peer, notice, stop);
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
            CurrentDeadline.Value = request.DeadlineUnixMs;
            stop.ThrowIfCancellationRequested();
            reply.Payload = await handler.Handle(peer, request.Payload, stop);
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
