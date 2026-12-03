using TGame;
using TGame.Server.Engine;

internal static class RouterMembershipChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var owner = new ServerProcess(ProcessType.BaseSvr, 1);
        var router = new ServerProcess(ProcessType.RouterSvr, 1);
        var node = services.CreateNode(owner, TestNodes.LoadConfiguration());
        var member = new DiscoveredProcess(router, "http://127.0.0.1:1", 20);
        node.UpdateRouterMembership([member]);
        var before = node.Snapshot;
        Require(before, member.Generation, false);

        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(router.Name));
        var link = node.RunLinkAsync(router.Name, "1", stream, stream, stop, generation: member.Generation);
        try
        {
            await before.Changed.WaitAsync(stop);
            Require(node.Snapshot, member.Generation, true);
            var previous = node.Snapshot;

            node.UpdateRouterMembership([member with { Generation = 21 }]);
            await previous.Changed.WaitAsync(stop);
            if (node.IfCurrent(previous, () => throw new Exception("Activated against obsolete membership.")))
            {
                throw new Exception("A stale snapshot passed the activation barrier.");
            }

            Require(node.Snapshot, 21, false);
            node.UpdateRouterMembership([member]);
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }

        Require(node.Snapshot, member.Generation, false);
        node.UpdateRouterMembership([]);
        if (node.Snapshot.Members.Count != 0)
        {
            throw new Exception("A departed router is still a member.");
        }
    }

    private static void Require(RouterSnapshot snapshot, long generation, bool connected)
    {
        if (snapshot.Members is not [var router] || router.Peer.Generation != generation || router.Connected != connected)
        {
            throw new Exception("Router discovery and connection state disagree.");
        }
    }
}
