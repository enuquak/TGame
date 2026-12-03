using System.Collections.Concurrent;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using TGame.Transport;

namespace TGame.Server.Engine;

public partial class ServerNode
{
    private const int ReconnectDelayMilliseconds = 500;
    private const int NoticeQueueCapacity = 64;
    private sealed class IncomingCall(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public volatile bool PeerCancelled;
        public Task Handling { get; set; } = Task.CompletedTask;
        public Task Cancelling { get; set; } = Task.CompletedTask;
    }

    private readonly ServerProcess process;
    private readonly object linkChanges = new();
    private readonly HashSet<string> sessions = [];
    private readonly TaskCompletionSource firstLinks = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, PeerLink> links = new();

    private readonly GameLog log;
    private readonly IdGenerator ids;
    private readonly ServerGroup startup;
    private readonly ZooKeeperProxy zooKeeper;
    private readonly ServerConfiguration configuration;

    public ServerNode(ServerProcess process, ServerConfiguration configuration, ServerGroup startup, ZooKeeperProxy zooKeeper,
        IdGenerator ids, GameLog log)
    {
        this.log = log;
        this.ids = ids;
        this.zooKeeper = zooKeeper;
        this.configuration = configuration;
        this.startup = startup;
        // 构造时仍校验实例编号，名称只通过身份对象派生。
        _ = process.Name;
        this.process = process;
        TryCompleteFirstLinks();
    }

    public string Name => process.Name;
    public PeerRpcMethods Methods { get; } = new();

    public Task FirstLinks => firstLinks.Task;
    public string Role => process.Role;
    public bool Ready => firstLinks.Task.IsCompletedSuccessfully;

    public Task<TReply> CallPeerAsync<TReply>(string peer, IMessage request, CancellationToken stop)
        where TReply : IMessage<TReply>, new()
    {
        ArgumentNullException.ThrowIfNull(request);
        stop.ThrowIfCancellationRequested();
        if (!ServerProcess.TryParse(peer, out _))
        {
            throw new ArgumentException("A process instance name is required.", nameof(peer));
        }

        if (!links.TryGetValue(peer, out var link))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"No connection to {peer}."));
        }

        return link.CallAsync<TReply>(request, ids.GenId(), stop);
    }

    public Task SendNoticeAsync(PeerIdentity peer, IMessage notice, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(notice);
        stop.ThrowIfCancellationRequested();
        if (!links.TryGetValue(peer.Name, out var link) || link.Generation != peer.Generation)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"No connection to the current instance of {peer.Name}."));
        }

        return link.SendNoticeAsync(notice, stop);
    }

    private Frame CreateHello() => new() { Hello = Name };

    internal bool AcceptsIncoming(string peer)
    {
        return ServerProcess.TryParse(peer, out var peerProcess) && configuration.Dials(peerProcess.Type, process.Type);
    }

    private async Task MaintainLinkAsync(DiscoveredProcess peer, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                await ConnectAsync(peer, stop);
                throw new IOException($"Link to {peer.Process.Name} closed.");
            }
            catch (Exception error) when (!stop.IsCancellationRequested &&
                (error is IOException or OperationCanceledException or TimeoutException || error is RpcException
                {
                    StatusCode: StatusCode.Unavailable or StatusCode.Cancelled
                    or StatusCode.Internal or StatusCode.AlreadyExists
                }))
            {
                await Task.Delay(ReconnectDelayMilliseconds, stop);
            }
        }
    }

    private async Task ConnectAsync(DiscoveredProcess peer, CancellationToken stop)
    {
        var id = ids.GenId();
        using var channel = GrpcChannel.ForAddress(peer.Address);
        var headers = new Metadata { { TransportProtocol.PeerHeader, Name }, { TransportProtocol.LinkHeader, id } };

        using var call = new ServerLink.ServerLinkClient(channel).Connect(headers, cancellationToken: stop);
        await call.RequestStream.WriteAsync(CreateHello(), stop);
        await RunLinkAsync(peer.Process.Name, id, call.ResponseStream, call.RequestStream, stop, generation: peer.Generation);
    }

    public async Task AcceptConnectAsync(string peer, string id, IAsyncStreamReader<Frame> input,
        IAsyncStreamWriter<Frame> output, CancellationToken stop)
    {
        if (!IdText.IsValid(id) || !AcceptsIncoming(peer))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Unexpected link."));
        }

        if (!Ready)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The receiving process is not ready."));
        }

        var generation = await zooKeeper.GetProcessGenerationAsync(peer, stop);
        if (generation is null)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Peer identity is not claimed."));
        }

        await RunLinkAsync(peer, id, input, output, stop, replyToHello: true, generation: generation.Value);
    }

    internal async Task RunLinkAsync(string peer, string id, IAsyncStreamReader<Frame> input,
        IAsyncStreamWriter<Frame> output, CancellationToken stop, bool replyToHello = false, long generation = 0)
    {
        var link = new PeerLink(Role, peer, id, output, log, generation);
        if (!await input.MoveNext(stop) || input.Current.Hello != peer)
        {
            throw new IOException($"Link to {peer} closed before handshake.");
        }

        lock (linkChanges)
        {
            if (!sessions.Add(peer))
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, $"Duplicate link to {peer}."));
            }
        }

        try
        {
            if (replyToHello)
            {
                await output.WriteAsync(CreateHello(), stop);
            }

            lock (linkChanges)
            {
                links[peer] = link;
                RefreshRouterConnections();
                log.Info(ServerLogEvents.LinkUp, Role, peer, link: id);
                TryCompleteFirstLinks();
            }

            await RunTransportAsync(new PeerIdentity(peer, generation), link, input, stop);
        }
        finally
        {
            CloseLink(link);
            lock (linkChanges)
            {
                sessions.Remove(peer);
            }
        }
    }

    private void CloseLink(PeerLink link)
    {
        lock (linkChanges)
        {
            if (links.TryRemove(new KeyValuePair<string, PeerLink>(link.Peer, link)))
            {
                RefreshRouterConnections();
            }
        }

        // 登记请求观察到断线错误前，成员快照必须先反映本连接已下线。
        link.Close();
    }

    private async Task RunTransportAsync(PeerIdentity peer, PeerLink link, IAsyncStreamReader<Frame> input, CancellationToken stop)
    {
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var incoming = new Dictionary<string, IncomingCall>();
        var ordered = Task.CompletedTask;
        // 只排被拒绝请求的 ID。拒绝回包也不能占住读取响应和取消帧的循环。
        var rejected = Channel.CreateBounded<string>(new BoundedChannelOptions(PeerLink.MaxInFlight)
        {
            SingleReader = true,
            SingleWriter = true
        });
        var notices = Channel.CreateBounded<Any>(new BoundedChannelOptions(NoticeQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        var dispatchNotices = DispatchNoticesAsync();
        var writeFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejects = ReplyToRejectedAsync();
        var read = ReadAsync();
        try
        {
            if (await Task.WhenAny(read, writeFailure.Task) == writeFailure.Task)
            {
                throw await writeFailure.Task;
            }

            await read;
        }
        finally
        {
            CloseLink(link);
            await transport.CancelAsync();
            rejected.Writer.TryComplete();
            notices.Writer.TryComplete();
            try
            {
                await read;
            }
            catch (OperationCanceledException) when (transport.IsCancellationRequested)
            {
            }
            finally
            {
                await dispatchNotices;
                await rejects;
                foreach (var call in incoming.Values)
                {
                    await call.Handling;
                    await call.Cancelling;
                    call.Cancellation.Dispose();
                }

                await link.Drained;
            }
        }

        async Task ReadAsync()
        {
            await foreach (var frame in input.ReadAllAsync(transport.Token))
            {
                switch (frame.BodyCase)
                {
                    case Frame.BodyOneofCase.Reply:
                        link.Receive(frame.Reply);
                        break;
                    case Frame.BodyOneofCase.Cancel:
                        if (string.IsNullOrWhiteSpace(frame.Cancel))
                        {
                            throw new InvalidDataException("Missing cancelled request ID.");
                        }

                        if (incoming.TryGetValue(frame.Cancel, out var call) && !call.PeerCancelled)
                        {
                            call.PeerCancelled = true;
                            call.Cancelling = call.Cancellation.CancelAsync();
                        }
                        break;
                    case Frame.BodyOneofCase.Notice:
                        if (!notices.Writer.TryWrite(frame.Notice))
                        {
                            log.Error(ServerLogEvents.PeerNoticeDropped, Role, peer.Name,
                                detail: $"Notice queue full: {frame.Notice.TypeUrl}");
                        }
                        break;
                    case Frame.BodyOneofCase.Request:
                        StartRequest(frame.Request);
                        break;
                    default:
                        throw new InvalidDataException("Invalid stream frame.");
                }
            }
        }

        async Task DispatchNoticesAsync()
        {
            try
            {
                await foreach (var notice in notices.Reader.ReadAllAsync(transport.Token))
                {
                    transport.Token.ThrowIfCancellationRequested();
                    try
                    {
                        await Methods.DispatchNoticeAsync(peer, notice, transport.Token);
                    }
                    catch (OperationCanceledException) when (transport.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception error)
                    {
                        log.Error(ServerLogEvents.PeerNoticeFailed, Role, peer.Name,
                            detail: $"{notice.TypeUrl}: {error.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (transport.IsCancellationRequested)
            {
            }
        }

        void StartRequest(RpcRequest request)
        {
            PeerLink.ValidateEnvelope(request.RequestId, request.Payload);
            foreach (var (key, previous) in incoming)
            {
                if (previous.Handling.IsCompleted && previous.Cancelling.IsCompletedSuccessfully)
                {
                    incoming.Remove(key);
                    previous.Cancellation.Dispose();
                }
            }

            if (incoming.ContainsKey(request.RequestId))
            {
                throw new InvalidDataException("Duplicate inbound request ID.");
            }

            if (incoming.Count >= PeerLink.MaxInFlight)
            {
                if (!rejected.Writer.TryWrite(request.RequestId))
                {
                    throw new IOException("Peer stopped draining overload replies.");
                }

                return;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var due = now + (long)PeerLink.RequestTimeout.TotalMilliseconds;
            if (request.DeadlineUnixMs != 0)
            {
                due = Math.Min(due, request.DeadlineUnixMs);
            }

            request.DeadlineUnixMs = due;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(transport.Token);
            if (due <= now)
            {
                cancellation.Cancel();
            }
            else
            {
                cancellation.CancelAfter(TimeSpan.FromMilliseconds(due - now));
            }

            var call = new IncomingCall(cancellation);
            incoming.Add(request.RequestId, call);
            var requiresOrder = Methods.RequiresOrder(request.Payload);
            var predecessor = requiresOrder ? ordered : Task.CompletedTask;
            // 按实体分队列的服务先按读帧顺序占位，数据库工作由队列异步执行。
            call.Handling = Methods.QueuesOnReceive(request.Payload)
                ? HandleAsync(request, predecessor, call)
                : Task.Run(() => HandleAsync(request, predecessor, call));
            if (requiresOrder)
            {
                ordered = call.Handling;
            }
        }

        async Task HandleAsync(RpcRequest request, Task predecessor, IncomingCall call)
        {
            try
            {
                await predecessor;
                var reply = await Methods.DispatchAsync(peer, request, call.Cancellation.Token);
                if (call.PeerCancelled)
                {
                    return;
                }

                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= request.DeadlineUnixMs)
                {
                    reply.Payload = null;
                    reply.Error = new RpcError { StatusCode = (int)StatusCode.DeadlineExceeded, Detail = "Request timed out." };
                }

                await link.WriteAsync(new Frame { Reply = reply }, transport.Token);
            }
            catch (Exception error)
            {
                writeFailure.TrySetResult(error);
            }
        }

        async Task ReplyToRejectedAsync()
        {
            try
            {
                await foreach (var requestId in rejected.Reader.ReadAllAsync(transport.Token))
                {
                    var reply = new RpcReply
                    {
                        RequestId = requestId,
                        Error = new RpcError { StatusCode = (int)StatusCode.ResourceExhausted, Detail = "Too many inbound peer calls." }
                    };
                    await link.WriteAsync(new Frame { Reply = reply }, transport.Token);
                }
            }
            catch (Exception error)
            {
                writeFailure.TrySetResult(error);
            }
        }
    }

    // 调用方持有 linkChanges；首次构造尚未发布节点时除外。
    private void TryCompleteFirstLinks()
    {
        // 首次达标后保持就绪，运行期断线只影响对应连接和 RPC。
        if (Ready)
        {
            return;
        }

        foreach (var target in configuration.GetDialTargets(process.Type))
        {
            int minimum = startup.GetStartupMinimum(target);
            int connected = links.Values.Count(link => ServerProcess.Parse(link.Peer).Type == target);
            if (connected < minimum)
            {
                return;
            }
        }

        if (firstLinks.TrySetResult())
        {
            log.Info(ServerLogEvents.LinksReady, Role, detail: links.Count.ToString());
        }
    }
}
