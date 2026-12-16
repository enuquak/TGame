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
        var absent = new ServerProcess(ProcessType.SceneSvr, 2);
        var persistent = new ServerProcess(ProcessType.SceneSvr, 3);
        try
        {
            var process = new ServerProcess(ProcessType.RouterSvr, 1);
            var node = new ServerNode(process, configuration, services.Startup, proxy, services.IdGenerator, services.Log);
            await using var app = await StartAsync(node, proxy, stop);
            using var channel = GrpcChannel.ForAddress(app.Urls.Single());
            var client = new ServerLink.ServerLinkClient(channel);

            Check(node.Ready, "RouterSvr has no outgoing dependencies.");
            await ExpectUnavailableAsync(client, scene.Name, stop);
            await proxy.RegisterProcessAsync(process, app.Urls.Single(), stop);
            var data = await owner.getDataAsync(PathFor(process)).WaitAsync(stop);
            Check(data.Stat.getVersion() == 0 && System.Text.Encoding.UTF8.GetString(data.Data) == app.Urls.Single(),
                "A process must publish its address in the initial create.");
            await owner.createAsync(PathFor(persistent), data.Data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT).WaitAsync(stop);
            await owner.createAsync(PathFor(scene), data.Data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
            await using var discovery = proxy.WatchProcessesAsync(configuration, stop).GetAsyncEnumerator(stop);
            Check(await discovery.MoveNextAsync(), "Missing the initial discovery snapshot.");
            Check(discovery.Current.Count == 1 && discovery.Current[0].Process == scene,
                "RouterSvr must discover incoming SceneSvr even when it has no outgoing targets.");
            Check(proxy.FindProcess(persistent) == null, "A persistent node entered the process cache.");
            using (var connection = client.Connect(Headers(scene.Name), cancellationToken: stop))
            {
                await connection.RequestStream.WriteAsync(new Frame { Hello = scene.Name }, stop);
                Check(await connection.ResponseStream.MoveNext(stop) && connection.ResponseStream.Current.Hello == process.Name,
                    "A ready process rejected a registered caller.");
            }

            await ExpectUnavailableAsync(client, absent.Name, stop);
            await ExpectUnavailableAsync(client, persistent.Name, stop);
            await app.StopAsync(stop);
            Console.WriteLine("PASS startup publication: single-write registration, readiness gate and registered peers.");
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
            throw new Exception("A connection without receiver readiness or a valid claimed identity was accepted.");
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
