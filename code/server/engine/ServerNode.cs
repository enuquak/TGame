using System.Collections.Concurrent;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using TGame.Transport;

namespace TGame.Server.Engine;

public partial class ServerNode
{
    private const int ReconnectDelayMilliseconds = 500;
    private const int RequestQueueCapacity = 64;

    private readonly ServerProcess process;
    private readonly object linkChanges = new();
    private readonly HashSet<ServerProcess> sessions = [];
    private readonly TaskCompletionSource firstLinks = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<ServerProcess, PeerLink> links = new();

    private readonly GameLog log;
    private readonly IdGenerator idGenerator;
    private readonly ServerGroup startup;
    private readonly ZooKeeperProxy zooKeeper;
    private readonly ServerConfiguration configuration;

    public ServerNode(ServerProcess process, ServerConfiguration configuration, ServerGroup startup, ZooKeeperProxy zooKeeper,
        IdGenerator idGenerator, GameLog log)
    {
        this.log = log;
        this.idGenerator = idGenerator;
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
        if (!ServerProcess.TryParse(peer, out var target))
        {
            throw new ArgumentException("A process instance name is required.", nameof(peer));
        }

        return CallPeerAsync<TReply>(target, request, stop);
    }

    public Task<TReply> CallPeerAsync<TReply>(ServerProcess peer, IMessage request, CancellationToken stop)
        where TReply : IMessage<TReply>, new()
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(request);
        stop.ThrowIfCancellationRequested();
        if (peer.ChannelId < 1 || !Enum.IsDefined(peer.Type))
        {
            throw new ArgumentException("A valid process instance is required.", nameof(peer));
        }

        if (!links.TryGetValue(peer, out var link))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"No connection to {peer.Name}."));
        }

        return link.CallAsync<TReply>(request, idGenerator.GenId(), stop);
    }

    private Frame CreateHello() => new() { Hello = Name };

    private static void ReceiveFrame(Frame frame, PeerLink link, ChannelWriter<Frame> requests)
    {
        switch (frame.BodyCase)
        {
            case Frame.BodyOneofCase.Reply:
                link.Receive(frame.Reply);
                return;

            case Frame.BodyOneofCase.Request:
                if (!requests.TryWrite(frame))
                {
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, "Peer request queue is full."));
                }

                return;

            default:
                throw new InvalidDataException("Invalid stream frame.");
        }
    }

    internal bool AcceptsIncoming(ServerProcess peer) => configuration.Dials(peer.Type, process.Type);

    private async Task MaintainLinkAsync(DiscoveredProcess peer, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                await ConnectAsync(peer, stop);
            }
            catch (Exception error) when (!stop.IsCancellationRequested &&
                (error is IOException or OperationCanceledException or TimeoutException || error is RpcException
                {
                    StatusCode: StatusCode.Unavailable or StatusCode.Cancelled
                    or StatusCode.Internal or StatusCode.AlreadyExists or StatusCode.ResourceExhausted
                }))
            {
                // 短暂故障和对端正常关闭都在下方等待重连。
            }

            await Task.Delay(ReconnectDelayMilliseconds, stop);
        }
    }

    private async Task ConnectAsync(DiscoveredProcess peer, CancellationToken stop)
    {
        var id = idGenerator.GenId();
        using var channel = GrpcChannel.ForAddress(peer.Address);
        var headers = new Metadata { { TransportProtocol.PeerHeader, Name }, { TransportProtocol.LinkHeader, id } };

        using var call = new ServerLink.ServerLinkClient(channel).Connect(headers, cancellationToken: stop);
        await call.RequestStream.WriteAsync(CreateHello(), stop);
        await RunLinkAsync(peer.Process, id, call.ResponseStream, call.RequestStream, stop,
            zkNodeCreationId: peer.ZkNodeCreationId);
    }

    public async Task AcceptConnectAsync(string peer, string id, IAsyncStreamReader<Frame> input,
        IAsyncStreamWriter<Frame> output, CancellationToken stop)
    {
        if (!IdText.IsValid(id) ||
            !ServerProcess.TryParse(peer, out var peerProcess) ||
            !AcceptsIncoming(peerProcess))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Unexpected link."));
        }

        if (!Ready)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The receiving process is not ready."));
        }

        if (process.Type == ProcessType.RouterSvr)
        {
            await RunClaimedLinkAsync(zooKeeper.Claims, peerProcess, id, input, output, stop);
            return;
        }

        var zkNodeCreationId = await zooKeeper.GetZkNodeCreationIdAsync(peerProcess, stop);
        if (zkNodeCreationId is null)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Peer identity is not claimed."));
        }

        await RunLinkAsync(peerProcess, id, input, output, stop,
            replyToHello: true, zkNodeCreationId: zkNodeCreationId.Value);
    }

    internal async Task RunClaimedLinkAsync(ZooKeeperProxy.ProcessClaims claims, ServerProcess peer, string id,
        IAsyncStreamReader<Frame> input, IAsyncStreamWriter<Frame> output, CancellationToken stop)
    {
        // 只跟踪通过拓扑校验的入站进程。占号可以早于地址发布。
        var claim = await claims.GetAsync(peer, refresh: true, stop);
        if (claim?.ZkNodeCreationId is not long zkNodeCreationId)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Peer identity is not claimed."));
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var link = RunLinkAsync(peer, id, input, output, lifetime.Token,
            replyToHello: true, zkNodeCreationId: zkNodeCreationId);
        try
        {
            while (await Task.WhenAny(link, claim.Changed, claims.SessionLost) == claim.Changed)
            {
                // 发布地址也会触发 Watch。同一次占号继续使用当前连接，重建后必须重新握手。
                claim = await claims.GetAsync(peer, refresh: false, stop);
                if (claim?.ZkNodeCreationId != zkNodeCreationId)
                {
                    break;
                }
            }
        }
        finally
        {
            if (!link.IsCompleted)
            {
                lifetime.Cancel();
            }

            try
            {
                await link;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                // 仅占号失效引起的本地断开由这里收尾。
            }
        }
    }

    internal async Task RunLinkAsync(ServerProcess peer, string id, IAsyncStreamReader<Frame> input,
        IAsyncStreamWriter<Frame> output, CancellationToken stop, bool replyToHello = false, long zkNodeCreationId = 0)
    {
        var peerName = peer.Name;
        if (!await input.MoveNext(stop) || input.Current.Hello != peerName)
        {
            throw new IOException($"Link to {peerName} closed before handshake.");
        }

        var link = new PeerLink(process, peer, id, output, log, zkNodeCreationId);
        lock (linkChanges)
        {
            if (!sessions.Add(peer))
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, $"Duplicate link to {peerName}."));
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
                log.Info(ServerLogEvents.LinkUp, Role, peerName, link: id);
                TryCompleteFirstLinks();
            }

            await RunTransportAsync(link, input, stop);
        }
        finally
        {
            lock (linkChanges)
            {
                sessions.Remove(peer);
                links.TryRemove(peer, out _);
            }

            link.Close();
        }
    }

    private async Task RunTransportAsync(PeerLink link, IAsyncStreamReader<Frame> input, CancellationToken stop)
    {
        // 请求输出与接收分开，写入回包时仍可接收当前连接上的响应。
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var queue = Channel.CreateBounded<Frame>(new BoundedChannelOptions(RequestQueueCapacity) { SingleReader = true, SingleWriter = true });
        var read = ReadAsync();
        var serve = ServeAsync();
        var finished = await Task.WhenAny(read, serve);

        transport.Cancel();
        queue.Writer.TryComplete();
        link.Close();
        try
        {
            await Task.WhenAll(read, serve);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            await finished;
        }

        async Task ReadAsync()
        {
            await foreach (var frame in input.ReadAllAsync(transport.Token))
            {
                ReceiveFrame(frame, link, queue.Writer);
            }
        }

        async Task ServeAsync()
        {
            await foreach (var frame in queue.Reader.ReadAllAsync(transport.Token))
            {
                var reply = await Methods.DispatchAsync(link.Identity, frame.Request, transport.Token);
                await link.WriteAsync(new Frame { Reply = reply }, transport.Token);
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
            int connected = links.Values.Count(link => link.Peer.Type == target);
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
