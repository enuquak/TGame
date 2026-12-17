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
        var snapshot = new Dictionary<ServerProcess, DiscoveredProcess>
        {
            [host] = new(host, "http://127.0.0.1:12345", zkNodeCreationId)
        };
        using var registry = new EntityRouterRegistryManager(() => snapshot);
        registry.Bind(node.Methods);

        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(host));
        var link = node.RunLinkAsync(host, "1", stream, stream, stop, zkNodeCreationId: zkNodeCreationId);
        try
        {
            var id = UInt128.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var registration = new EntityRegistration { EntityId = id, RegistrationId = "9223372036854775808" };
            stream.Input.Writer.TryWrite(RpcFrames.Request(registration, "2"));
            var response = await stream.Output.Reader.ReadAsync(stop);
            var registrationReceipt = PeerLink.ReadReply<EntityReceipt>(response.Reply);
            var expected = new EntityRegistrationInfo(new PeerIdentity(host, zkNodeCreationId), registration.RegistrationId);
            if (response.Reply.RequestId != "2" ||
                registrationReceipt.OperationId != 1 ||
                registry.FindEntityRegistration(id, stop) != expected)
            {
                throw new Exception("The transport lost the registering peer or its ZooKeeper node creation ID.");
            }

            stream.Input.Writer.TryWrite(RpcFrames.Request(new EntityWithdrawal { EntityId = id, RegistrationId = registration.RegistrationId }, "3"));
            var withdrawalReceipt = PeerLink.ReadReply<EntityReceipt>((await stream.Output.Reader.ReadAsync(stop)).Reply);
            if (withdrawalReceipt.OperationId != 2 || registry.FindEntityRegistration(id, stop) is not null)
            {
                throw new Exception("The withdrawal did not reach the router.");
            }
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }
    }
}
