using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using org.apache.zookeeper;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal sealed class StartupPublicationChecks(TestServices services)
{
    public async Task RunAsync(CancellationToken stop)
    {
        var configuration = ServerConfiguration.LoadSelected();
        var configured = configuration.ZooKeeperOptions;
        var options = configured with { DiscoveryRoot = configured.DiscoveryRoot + "/startup-check-" + Guid.NewGuid().ToString("N") };
        await using var proxy = new ZooKeeperProxy(options, services.Log);
        await proxy.InitializeAsync(stop);
        var owner = new ZooKeeper(options.Endpoint, options.SessionTimeoutMilliseconds, new WatcherStub());
        var scene = new ServerProcess(ProcessType.SceneSvr, 1);
        var late = new ServerProcess(ProcessType.SceneSvr, 2);
        var persistent = new ServerProcess(ProcessType.SceneSvr, 3);
        try
        {
            var process = new ServerProcess(ProcessType.RouterSvr, 1);
            var node = new ServerNode(process, configuration, services.Startup, proxy, services.IdGenerator, services.Log);
            using var registry = new EntityRouterRegistryManager(proxy, configuration.Router, services.Log);
            registry.Bind(node.Methods);
            await using var app = await StartAsync(node, proxy, stop);
            using var channel = GrpcChannel.ForAddress(app.Urls.Single());
            var client = new ServerLink.ServerLinkClient(channel);

            Check(node.Ready, "RouterSvr has no outgoing dependencies.");
            await ExpectUnavailableAsync(client, scene.Name, stop);
            await proxy.RegisterProcessAsync(process, app.Urls.Single(), stop);
            var data = await owner.getDataAsync(PathFor(process)).WaitAsync(stop);
            var published = ZooKeeperProxy.DecodePublication(process, data.Data, data.Stat.getCzxid());
            Check(data.Stat.getVersion() == 0 && published.Address == app.Urls.Single() && published.RecoveredOperationId == 0,
                "A process must publish its address and recovery position in the initial create.");
            var address = System.Text.Encoding.UTF8.GetBytes(app.Urls.Single());
            await owner.createAsync(PathFor(persistent), address, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT).WaitAsync(stop);
            await owner.createAsync(PathFor(scene), address, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);

            // 对端已有临时节点，首份快照发布前仍应拒绝握手。
            await ExpectUnavailableAsync(client, scene.Name, stop);
            await using var discovery = proxy.WatchProcessesAsync(configuration, stop).GetAsyncEnumerator(stop);
            Check(await discovery.MoveNextAsync(), "Missing the initial discovery snapshot.");
            Check(discovery.Current.Count == 1 && discovery.Current.ContainsKey(scene),
                "RouterSvr must discover incoming SceneSvr even when it has no outgoing targets.");
            Check(proxy.FindProcess(persistent) == null, "A persistent node entered the process cache.");
            await ExpectUnavailableAsync(client, persistent.Name, stop);

            // 暂不拉取下一份快照，确认缓存未命中时不会回查 ZooKeeper。
            await owner.createAsync(PathFor(late), address, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
            await ExpectUnavailableAsync(client, late.Name, stop);
            Check(await discovery.MoveNextAsync() && discovery.Current.ContainsKey(late),
                "Discovery did not publish the new caller.");
            using (var connection = client.Connect(Headers(late.Name), cancellationToken: stop))
            {
                await connection.RequestStream.WriteAsync(new Frame { Hello = late.Name }, stop);
                Check(await connection.ResponseStream.MoveNext(stop) && connection.ResponseStream.Current.Hello == process.Name,
                    "A ready process rejected a caller after the snapshot refresh.");

                var registration = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "201" };
                var request = RpcFrames.Request(registration, services.IdGenerator.GenId());
                await connection.RequestStream.WriteAsync(request, stop);
                Check(await connection.ResponseStream.MoveNext(stop), "Missing registration reply.");
                PeerLink.ReadReply<RspRegisterRouterEntity>(connection.ResponseStream.Current.Reply);

                // 暂停发布下一份快照，确认查询不会绕过快照直接读取 ZooKeeper。
                await owner.deleteAsync(PathFor(late)).WaitAsync(stop);
                var peer = new PeerIdentity(late, discovery.Current[late].ZkNodeCreationId);
                var registered = await registry.FindEntityRegistrationAsync(registration.EntityId, stop);
                Check(registered?.Peer == peer, "The registration did not use the same snapshot as the handshake.");
                Check(await discovery.MoveNextAsync() && !discovery.Current.ContainsKey(late),
                    "Discovery did not remove the caller.");
                var expired = await registry.FindEntityRegistrationAsync(registration.EntityId, stop);
                Check(expired is null, "The registration outlived its host in the refreshed snapshot.");
            }

            await app.StopAsync(stop);
            Console.WriteLine("PASS startup publication: single-write registration, readiness gate, handshake and entity registration snapshot.");
        }
        finally
        {
            await proxy.DisposeAsync();
            try
            {
                var children = await owner.getChildrenAsync(options.DiscoveryRoot);
                foreach (var child in children.Children)
                {
                    await owner.deleteAsync(options.DiscoveryRoot + "/" + child);
                }

                await owner.deleteAsync(options.DiscoveryRoot);
            }
            finally
            {
                await owner.closeAsync();
            }
        }

        string PathFor(ServerProcess process) => options.DiscoveryRoot + "/server-" + process.Name;
    }

    private static async Task<WebApplication> StartAsync(ServerNode node, ZooKeeperProxy proxy, CancellationToken stop)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(node);
        builder.Services.AddSingleton(proxy);
        var app = builder.Build();
        app.MapGrpcService<LinkService>();
        await app.StartAsync(stop);
        return app;
    }

    private async Task ExpectUnavailableAsync(ServerLink.ServerLinkClient client, string peer, CancellationToken stop)
    {
        using var connection = client.Connect(Headers(peer), cancellationToken: stop);
        try
        {
            await connection.RequestStream.WriteAsync(new Frame { Hello = peer }, stop);
            await connection.ResponseStream.MoveNext(stop);
            throw new Exception("A connection was accepted before the receiver was ready or the caller was discovered.");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
        {
        }
    }

    private Metadata Headers(string peer) => new()
    {
        { TransportProtocol.PeerHeader, peer },
        { TransportProtocol.LinkHeader, services.IdGenerator.GenId() }
    };

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class WatcherStub : Watcher
    {
        public override Task process(WatchedEvent evt) => Task.CompletedTask;
    }
}
