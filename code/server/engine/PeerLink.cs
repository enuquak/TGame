using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class PeerLink(ServerProcess local, ServerProcess peer, string id, IAsyncStreamWriter<Frame> output,
    GameLog log, long zkNodeCreationId = 0)
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    private readonly SemaphoreSlim writer = new(1);
    private readonly CancellationTokenSource closed = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RpcReply>> waiting = new();

    public PeerIdentity Identity { get; } = new(peer, zkNodeCreationId);
    public ServerProcess Peer => Identity.Process;

    public async Task WriteAsync(Frame frame, CancellationToken stop)
    {
        await writer.WaitAsync(stop);
        try
        {
            await output.WriteAsync(frame, stop);
        }
        finally
        {
            writer.Release();
        }
    }

    public async Task<TReply> CallAsync<TReply>(IMessage message, string requestId, CancellationToken stop,
        TimeSpan? timeout = null)
        where TReply : IMessage<TReply>, new()
    {
        var request = new RpcRequest { RequestId = requestId, Payload = Any.Pack(message) };
        var response = await CallAsync(request, stop, timeout);
        return ReadReply<TReply>(response);
    }

    internal async Task<RpcReply> CallAsync(RpcRequest request, CancellationToken stop,
        TimeSpan? timeout = null)
    {
        ValidateEnvelope(request.RequestId, request.Payload);
        stop.ThrowIfCancellationRequested();
        // 断线同时中断等待写锁、正在写入和等待响应的调用。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop, closed.Token);
        deadline.CancelAfter(timeout ?? RequestTimeout);
        var requestId = request.RequestId;
        var reply = new TaskCompletionSource<RpcReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!waiting.TryAdd(requestId, reply))
        {
            throw new InvalidDataException("Duplicate request ID.");
        }

        try
        {
            await WriteAsync(new Frame { Request = request }, deadline.Token);

            return await reply.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (closed.IsCancellationRequested)
            {
                throw new IOException($"Link {local.Role}-{Identity.Name} closed.");
            }

            throw new TimeoutException("The RPC request timed out.");
        }
        finally
        {
            waiting.TryRemove(requestId, out _);
        }
    }

    internal static void ValidateEnvelope(string requestId, Any? payload)
    {
        if (string.IsNullOrWhiteSpace(requestId) || payload is null || string.IsNullOrWhiteSpace(payload.TypeUrl))
        {
            throw new InvalidDataException("RPC requires a request ID and a typed payload.");
        }
    }

    internal static TReply ReadReply<TReply>(RpcReply response) where TReply : IMessage<TReply>, new()
    {
        if (response.Error is { } error)
        {
            throw new RpcException(new Status((StatusCode)error.StatusCode, error.Detail));
        }

        if (!response.Payload.Is(new TReply().Descriptor))
        {
            throw new InvalidDataException("Unexpected RPC reply type.");
        }

        return response.Payload.Unpack<TReply>();
    }

    public void Receive(RpcReply reply)
    {
        if (reply.Error is { } error)
        {
            if (string.IsNullOrWhiteSpace(reply.RequestId) ||
                reply.Payload is not null ||
                !System.Enum.IsDefined((StatusCode)error.StatusCode) ||
                error.StatusCode == (int)StatusCode.OK)
            {
                throw new InvalidDataException("Invalid RPC error reply.");
            }
        }
        else
        {
            ValidateEnvelope(reply.RequestId, reply.Payload);
        }

        if (!waiting.TryGetValue(reply.RequestId, out var request))
        {
            // A timed-out call has already relinquished its slot on this shared stream.
            log.Error(ServerLogEvents.UnmatchedReply, local.Role, Identity.Name, reply.RequestId, link: id);
            return;
        }

        request.TrySetResult(reply);
    }

    public void Close() => closed.Cancel();
}
