using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class EntityRouterRegistryManagerTransportChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var directory = Directory.CreateTempSubdirectory("tgame-router-");
        try
        {
            var options = new RouterOptions { DataDirectory = directory.FullName, SnapshotInterval = 2 };
            await CheckRegistrationRepliesAsync(services, options, stop);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckRegistrationRepliesAsync(TestServices services, RouterOptions options, CancellationToken stop)
    {
        var router = RouterOptions.Instance;
        var host = new ServerProcess(ProcessType.BaseSvr, 1);
        var node = services.CreateNode(router, TestNodes.LoadConfiguration());
        const long zkNodeCreationId = 23;
        var snapshot = new Dictionary<ServerProcess, DiscoveredProcess>
        {
            [host] = new(host, "http://127.0.0.1:12345", zkNodeCreationId)
        };
        var id = UInt128.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var process = new PeerIdentity(host, zkNodeCreationId);
        using (var registry = new EntityRouterRegistryManager(() => snapshot, options, services.Log))
        {
            registry.RestoreAndBind(node.Methods);
            await CheckRpcRepliesAsync(node, registry, process, id, stop);
        }

        using var restarted = new EntityRouterRegistryManager(() => snapshot, options, services.Log);
        var recovered = restarted.RestoreAndBind(new PeerRpcMethods());
        var registration = await restarted.FindEntityRegistrationAsync(id, stop);
        if (recovered != 3 || registration?.Peer != process)
        {
            throw new Exception("Router did not recover the registration following the snapshot.");
        }
    }

    private static async Task CheckRpcRepliesAsync(
        ServerNode node,
        EntityRouterRegistryManager registry,
        PeerIdentity process,
        string id,
        CancellationToken stop)
    {
        var host = process.Process;
        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(host));
        var link = node.RunLinkAsync(host, "1", stream, stream, stop, zkNodeCreationId: process.ZkNodeCreationId);
        try
        {
            var registration = new ReqRegisterRouterEntity { EntityId = id, RegistrationId = "9223372036854775808" };
            stream.Input.Writer.TryWrite(RpcFrames.Request(registration, "2"));
            var response = await stream.Output.Reader.ReadAsync(stop);
            var registrationResponse = PeerLink.ReadReply<RspRegisterRouterEntity>(response.Reply);
            var expected = new EntityRegistrationInfo(process, registration.RegistrationId);
            var actual = await registry.FindEntityRegistrationAsync(id, stop);
            if (response.Reply.RequestId != "2" ||
                registrationResponse.OperationId != 1 ||
                actual != expected)
            {
                throw new Exception("The transport lost the registering peer or its ZooKeeper node creation ID.");
            }

            var cancellation = new ReqCancelRegisterRouterEntity
            {
                EntityId = id,
                RegistrationId = registration.RegistrationId
            };
            stream.Input.Writer.TryWrite(RpcFrames.Request(cancellation, "3"));
            var cancellationReply = await stream.Output.Reader.ReadAsync(stop);
            var cancellationResponse = PeerLink.ReadReply<RspCancelRegisterRouterEntity>(cancellationReply.Reply);
            var afterCancellation = await registry.FindEntityRegistrationAsync(id, stop);
            if (cancellationResponse.OperationId != 2 || afterCancellation is not null)
            {
                throw new Exception("The cancellation did not reach the router.");
            }

            var change = new RouterEntityChange
            {
                EntityId = id,
                RegistrationId = "9223372036854775809",
                ChangeType = RouterEntityChangeType.Register
            };
            var batch = new ReqBatchChangeRouterEntities { Changes = { change } };
            stream.Input.Writer.TryWrite(RpcFrames.Request(batch, "4"));
            var batchReply = await stream.Output.Reader.ReadAsync(stop);
            var batchResponse = PeerLink.ReadReply<RspBatchChangeRouterEntities>(batchReply.Reply);
            if (batchResponse.OperationId != 3)
            {
                throw new Exception("The batch reply lost the durable operation ID.");
            }
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }
    }
}
