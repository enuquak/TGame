using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class PeerLink(string role, string peer, string id, IAsyncStreamWriter<Frame> output, GameLog log, long generation = 0)
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    internal const int MaxInFlight = 64;
    private bool closed;
    // 调用方释放 ID 后，不支持取消的写入仍占用在途容量，直到写入和取消帧收尾。
    private int activeCalls;
    private int activeNotices;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Drained => drained.Task;
    private readonly object pendingChanges = new();
    private readonly Dictionary<string, TaskCompletionSource<RpcReply>> waiting = new();
    private readonly SemaphoreSlim writer = new(1);

    public string Peer => peer;
    public long Generation => generation;

    public async Task WriteAsync(Frame frame, CancellationToken stop)
    {
        await writer.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            await output.WriteAsync(frame, stop).WaitAsync(stop).ConfigureAwait(false);
        }
        finally
        {
            writer.Release();
        }
    }

    internal async Task SendNoticeAsync(IMessage notice, CancellationToken stop)
    {
        var frame = new Frame { Notice = Any.Pack(notice) };
        lock (pendingChanges)
        {
            if (closed)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, $"Link {role}-{peer} closed."));
            }

            activeNotices++;
        }

        try
        {
            using var queued = CancellationTokenSource.CreateLinkedTokenSource(stop, lifetime.Token);
            await writer.WaitAsync(queued.Token).ConfigureAwait(false);
            try
            {
                queued.Token.ThrowIfCancellationRequested();
                // 写入开始后只随连接关闭而取消，避免调用方取消一次通知时中断共享流。
                await output.WriteAsync(frame, lifetime.Token).WaitAsync(lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                writer.Release();
            }
        }
        finally
        {
            lock (pendingChanges)
            {
                activeNotices--;
                CompleteIfDrained();
            }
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
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var due = checked(now + (long)(timeout ?? RequestTimeout).TotalMilliseconds);
        var upstream = PeerRpcMethods.CurrentDeadline.Value;
        if (upstream != 0)
        {
            due = Math.Min(due, upstream);
        }

        if (due <= now)
        {
            throw new TimeoutException("The RPC request timed out.");
        }

        request.DeadlineUnixMs = due;
        var requestId = request.RequestId;
        var reply = new TaskCompletionSource<RpcReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (pendingChanges)
        {
            if (closed)
            {
                throw new IOException($"Link {role}-{peer} closed.");
            }

            if (activeCalls >= MaxInFlight)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many pending peer calls."));
            }

            if (!waiting.TryAdd(requestId, reply))
            {
                throw new InvalidDataException("Duplicate request ID.");
            }

            activeCalls++;
        }

        var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop, lifetime.Token);
        Task? sent = null;
        bool ownsWriter = false;
        bool cancelPending = false;
        try
        {
            deadline.CancelAfter(TimeSpan.FromMilliseconds(due - now));
            await writer.WaitAsync(deadline.Token).ConfigureAwait(false);
            ownsWriter = true;
            deadline.Token.ThrowIfCancellationRequested();
            sent = output.WriteAsync(new Frame { Request = request }, deadline.Token);
            await sent.WaitAsync(deadline.Token).ConfigureAwait(false);
            writer.Release();
            ownsWriter = false;

            return await reply.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (deadline.IsCancellationRequested &&
            (error is OperationCanceledException || error is RpcException { StatusCode: StatusCode.Cancelled }))
        {
            cancelPending = sent is not null;
            if (lifetime.IsCancellationRequested)
            {
                throw new IOException($"Link {role}-{peer} closed.", error);
            }

            stop.ThrowIfCancellationRequested();
            throw new TimeoutException("The RPC request timed out.", error);
        }
        finally
        {
            lock (pendingChanges)
            {
                waiting.Remove(requestId);
            }

            if (cancelPending)
            {
                _ = CancelAfterSendAsync();
            }
            else
            {
                Finish();
            }
        }

        async Task CancelAfterSendAsync()
        {
            try
            {
                // 写入支持取消时，失败的请求不会留下取消帧。若写入实际成功，先撤销再释放写锁。
                await sent!.WaitAsync(lifetime.Token).ConfigureAwait(false);
                var frame = new Frame { Cancel = requestId };
                if (ownsWriter)
                {
                    await output.WriteAsync(frame, lifetime.Token).WaitAsync(lifetime.Token).ConfigureAwait(false);
                }
                else
                {
                    await WriteAsync(frame, lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (deadline.IsCancellationRequested)
            {
                // 请求未写出或流已关闭，对端仍有独立截止时间。
            }
            finally
            {
                Finish();
            }
        }

        void Finish()
        {
            if (ownsWriter)
            {
                writer.Release();
            }

            deadline.Dispose();
            lock (pendingChanges)
            {
                activeCalls--;
                CompleteIfDrained();
            }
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

        TaskCompletionSource<RpcReply>? request;
        lock (pendingChanges)
        {
            waiting.TryGetValue(reply.RequestId, out request);
        }

        if (request is null)
        {
            // A timed-out call has already relinquished its slot on this shared stream.
            log.Error(ServerLogEvents.UnmatchedReply, role, peer, reply.RequestId, link: id);
            return;
        }

        request.TrySetResult(reply);
    }

    // 调用方持有 pendingChanges。
    private void CompleteIfDrained()
    {
        if (closed && activeCalls == 0 && activeNotices == 0)
        {
            drained.TrySetResult();
        }
    }

    public void Close()
    {
        lock (pendingChanges)
        {
            closed = true;
            CompleteIfDrained();
        }

        lifetime.Cancel();
    }
}
