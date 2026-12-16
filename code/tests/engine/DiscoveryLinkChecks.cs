using System.Net;
using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal sealed class DiscoveryLinkChecks(TestServices services)
{
    public async Task RunAsync(CancellationToken stop)
    {
        var configuration = TestNodes.LoadConfiguration();
        var first = new DiscoveryPeer(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), services.IdGenerator);
        var second = new DiscoveryPeer(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 2), services.IdGenerator);
        var third = new DiscoveryPeer(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 3), services.IdGenerator, rejectFirst: true);
        await using var firstApp = await StartAsync(first, stop);
        await using var secondApp = await StartAsync(second, stop);
        await using var thirdApp = await StartAsync(third, stop);
        var router1 = new DiscoveredProcess(new ServerProcess(ProcessType.RouterSvr, 1), firstApp.Urls.Single(), 1);
        var router2 = new DiscoveredProcess(new ServerProcess(ProcessType.RouterSvr, 2), secondApp.Urls.Single(), 2);
        var router3 = new DiscoveredProcess(new ServerProcess(ProcessType.RouterSvr, 3), thirdApp.Urls.Single(), 3);
        var incoming = new DiscoveredProcess(new ServerProcess(ProcessType.GateSvr, 1), "invalid-address", 4);
        var changes = Channel.CreateUnbounded<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>>();
        var counts = System.Enum.GetValues<ProcessType>().ToDictionary(type => type, _ => 1);
        counts[ProcessType.RouterSvr] = 2;
        var node = new ServerNode(new ServerProcess(ProcessType.LoginSvr, 1), configuration, new ServerGroup(counts),
            services.ZooKeeper, services.IdGenerator, services.Log);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var maintenance = node.MaintainConnectionsAsync(changes.Reader.ReadAllAsync(lifetime.Token), lifetime.Token);
        try
        {
            // GateSvr 主动连接 LoginSvr，本端不能反向拨号。
            Publish(incoming, router1);
            var old = await first.Connections.Reader.ReadAsync(stop);
            await old.Handshaken.Task.WaitAsync(stop);
            if (node.FirstLinks.IsCompleted || node.Ready)
            {
                throw new Exception("Discovery completed startup before two Routers were connected.");
            }

            Publish(router1 with { }, router2);
            var extra = await second.Connections.Reader.ReadAsync(stop);
            await extra.Handshaken.Task.WaitAsync(stop);
            await node.FirstLinks.WaitAsync(stop);
            if (old.Closed.Task.IsCompleted)
            {
                throw new Exception("An equivalent process record restarted an existing connection.");
            }

            Publish(router1, router2, router3);
            // 对端队列满只结束本次连接，不需要新的发现快照就能重连。
            var rejected = await third.Connections.Reader.ReadAsync(stop);
            await rejected.Closed.Task.WaitAsync(stop);
            var late = await third.Connections.Reader.ReadAsync(stop);
            await late.Handshaken.Task.WaitAsync(stop);
            if (!node.Ready)
            {
                throw new Exception("Adding an extra RouterSvr revoked readiness.");
            }

            Publish(router2);
            await old.Closed.Task.WaitAsync(stop);
            await late.Closed.Task.WaitAsync(stop);
            if (!node.Ready)
            {
                throw new Exception("Removing a redundant RouterSvr revoked readiness.");
            }

            Publish(router2 with { ZkNodeCreationId = 3 });
            await extra.Closed.Task.WaitAsync(stop);
            var replacement = await second.Connections.Reader.ReadAsync(stop);
            await replacement.Handshaken.Task.WaitAsync(stop);
            Publish();
            await replacement.Closed.Task.WaitAsync(stop);
            if (!node.Ready)
            {
                throw new Exception("Removing all discovered peers revoked completed startup readiness.");
            }

            Publish(router1);
            var restored = await first.Connections.Reader.ReadAsync(stop);
            await restored.Handshaken.Task.WaitAsync(stop);
            if (!node.Ready)
            {
                throw new Exception("Reconnecting a RouterSvr revoked readiness.");
            }

            changes.Writer.TryComplete(new InvalidDataException("Discovery failed."));
            try
            {
                await maintenance;
                throw new Exception("Discovery failure was hidden.");
            }
            catch (InvalidDataException)
            {
            }

            try
            {
                await node.CallPeerAsync<Empty>(router1.Process, new Empty(), stop);
                throw new Exception("Discovery ended before its active connections were cleaned up.");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
            {
            }

            Console.WriteLine("PASS real gRPC startup minimum=2, late joins, removal below minimum, replacement, recovery and cleanup.");
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await maintenance;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (InvalidDataException) when (changes.Reader.Completion.IsFaulted)
            {
            }
        }

        void Publish(params DiscoveredProcess[] peers)
        {
            changes.Writer.TryWrite(peers.ToDictionary(peer => peer.Process));
        }
    }

    private static async Task<WebApplication> StartAsync(DiscoveryPeer peer, CancellationToken stop)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(peer);
        var app = builder.Build();
        app.MapGrpcService<DiscoveryPeer>();
        await app.StartAsync(stop);
        return app;
    }
}

internal sealed class DiscoveryPeer(string name, IdGenerator idGenerator, bool rejectFirst = false) : ServerLink.ServerLinkBase
{
    internal sealed class Connection
    {
        internal TaskCompletionSource Handshaken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal Channel<Connection> Connections { get; } = Channel.CreateUnbounded<Connection>();

    public override async Task Connect(IAsyncStreamReader<Frame> input, IServerStreamWriter<Frame> output, ServerCallContext context)
    {
        var connection = new Connection();
        try
        {
            if (!await input.MoveNext(context.CancellationToken) || input.Current.Hello != ServerProcess.FormatName(nameof(ProcessType.LoginSvr), 1))
            {
                throw new InvalidDataException("Unexpected caller identity.");
            }

            await output.WriteAsync(new Frame { Hello = name }, context.CancellationToken);
            var requestId = idGenerator.GenId();
            await output.WriteAsync(RpcFrames.Request(new Empty(), requestId), context.CancellationToken);
            Connections.Writer.TryWrite(connection);
            await foreach (var frame in input.ReadAllAsync(context.CancellationToken))
            {
                if (frame.Reply?.RequestId != requestId ||
                    frame.Reply.Error?.StatusCode != (int)StatusCode.Unimplemented)
                {
                    throw new InvalidDataException("Expected an unimplemented reply after the process handshake.");
                }

                if (rejectFirst)
                {
                    rejectFirst = false;
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, "Peer request queue is full."));
                }

                connection.Handshaken.TrySetResult();
            }
        }
        finally
        {
            connection.Closed.TrySetResult();
        }
    }
}
