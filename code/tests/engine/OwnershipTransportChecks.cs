using Google.Protobuf.WellKnownTypes;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class OwnershipTransportChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var router = new ServerProcess(ProcessType.RouterSvr, 1);
        var owner = new ServerProcess(ProcessType.BaseSvr, 1);
        var node = services.CreateNode(router, TestNodes.LoadConfiguration());
        const long generation = 23;
        var ownership = new RouterOwnership((process, _) => Task.FromResult<long?>(process == owner ? generation : null));
        ownership.Bind(node.Methods);

        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(owner));
        var link = node.RunLinkAsync(owner, "1", stream, stream, stop, generation: generation);
        try
        {
            var registration = new EntityRegistration { EntityId = "12", RegistrationId = "13" };
            stream.Input.Writer.TryWrite(RpcFrames.Request(registration, "2"));
            var response = await stream.Output.Reader.ReadAsync(stop);
            PeerLink.ReadReply<Empty>(response.Reply);
            if (response.Reply.RequestId != "2" || await ownership.FindEntityOwnerAsync("12", stop) != new PeerIdentity(owner, generation))
            {
                throw new Exception("The transport lost the registering peer or its ZooKeeper generation.");
            }

            stream.Input.Writer.TryWrite(RpcFrames.Request(new EntityWithdrawal { EntityId = "12", RegistrationId = "13" }, "3"));
            PeerLink.ReadReply<Empty>((await stream.Output.Reader.ReadAsync(stop)).Reply);
            if (await ownership.FindEntityOwnerAsync("12", stop) is not null)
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
