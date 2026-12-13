using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using org.apache.zookeeper;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class EntityRouterRegistryManagerTransportChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var router = new ServerProcess(ProcessType.RouterSvr, 1);
        var host = new ServerProcess(ProcessType.BaseSvr, 1);
        var node = services.CreateNode(router, TestNodes.LoadConfiguration());
        const long zkNodeCreationId = 23;
        var session = new ZooKeeperSession();
        session.StateChanged(Watcher.Event.KeeperState.SyncConnected);
        long? current = zkNodeCreationId;
        var changes = Channel.CreateUnbounded<ZooKeeperProxy.ProcessClaim>();
        var claims = new ZooKeeperProxy.ProcessClaims(session, (process, watch, _) =>
        {
            if (watch is not null)
            {
                changes.Writer.TryWrite(watch);
            }

            return Task.FromResult(process == host ? current : null);
        });
        var registry = new EntityRouterRegistryManager(claims);
        registry.Bind(node.Methods);

        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(host));
        var link = node.RunClaimedLinkAsync(claims, host, "1", stream, stream, stop);
        try
        {
            await stream.Output.Reader.ReadAsync(stop);
            // 空地址发布触发数据 Watch。占号未变，原连接应继续使用。
            var initial = await changes.Reader.ReadAsync(stop);
            initial.Invalidate();
            var published = await changes.Reader.ReadAsync(stop);
            var registration = new EntityRegistration { EntityId = "12", RegistrationId = "13" };
            stream.Input.Writer.TryWrite(RpcFrames.Request(registration, "2"));
            var response = await stream.Output.Reader.ReadAsync(stop);
            PeerLink.ReadReply<Empty>(response.Reply);
            var expected = new EntityRegistrationInfo(new PeerIdentity(host, zkNodeCreationId), registration.RegistrationId);
            if (response.Reply.RequestId != "2" || await registry.FindEntityRegistrationAsync("12", stop) != expected)
            {
                throw new Exception("The transport lost the registering peer or its ZooKeeper node creation ID.");
            }

            // 仅 gRPC 断开时保留原登记。同一进程重连后仍可撤销。
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
            if (await registry.FindEntityRegistrationAsync("12", stop) != expected)
            {
                throw new Exception("A transport disconnect retired a live registration.");
            }

            stream = new FrameStream();
            stream.Input.Writer.TryWrite(TestNodes.Hello(host));
            link = node.RunClaimedLinkAsync(claims, host, "4", stream, stream, stop);
            await stream.Output.Reader.ReadAsync(stop);
            stream.Input.Writer.TryWrite(RpcFrames.Request(new EntityWithdrawal { EntityId = "12", RegistrationId = "13" }, "3"));
            PeerLink.ReadReply<Empty>((await stream.Output.Reader.ReadAsync(stop)).Reply);
            if (await registry.FindEntityRegistrationAsync("12", stop) is not null)
            {
                throw new Exception("The withdrawal did not reach the router.");
            }

            current = zkNodeCreationId + 1;
            published.Invalidate();
            await link.WaitAsync(stop);
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }
    }
}
