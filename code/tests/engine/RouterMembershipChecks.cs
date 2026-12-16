using TGame;
using TGame.Server.Engine;

internal static class RouterMembershipChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var router = new ServerProcess(ProcessType.RouterSvr, 1);
        var node = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), TestNodes.LoadConfiguration());
        var member = new DiscoveredProcess(router, "http://127.0.0.1:12345", 20);
        var other = new DiscoveredProcess(new ServerProcess(ProcessType.DBMgrSvr, 1), "http://127.0.0.1:12346", 21);
        node.UpdateRouterMembership([member, other]);
        var before = node.Routers;
        Require(before, member.ZkNodeCreationId, false);

        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(router));
        var link = node.RunLinkAsync(router, "1", stream, stream, stop, zkNodeCreationId: member.ZkNodeCreationId);
        try
        {
            await before.Changed.WaitAsync(stop);
            var connected = node.Routers;
            Require(connected, member.ZkNodeCreationId, true);
            node.UpdateRouterMembership([member with { }]);
            if (connected.Changed.IsCompleted || !ReferenceEquals(connected, node.Routers))
            {
                throw new Exception("无关进程变化不应唤醒实体登记。");
            }

            node.UpdateRouterMembership([member with { ZkNodeCreationId = 22 }]);
            await connected.Changed.WaitAsync(stop);
            if (node.TryUseRouters(connected, () => throw new Exception("旧快照仍可激活实体。")))
            {
                throw new Exception("成员变化后仍接受旧快照。");
            }

            Require(node.Routers, 22, false);
            node.UpdateRouterMembership([member]);
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }

        Require(node.Routers, member.ZkNodeCreationId, false);
        node.UpdateRouterMembership([]);
        if (node.Routers.Members.Count != 0)
        {
            throw new Exception("已退出的 Router 仍在成员表中。");
        }
    }

    private static void Require(RouterSnapshot snapshot, long zkNodeCreationId, bool connected)
    {
        if (snapshot.Members is not [var router] ||
            router.Peer.ZkNodeCreationId != zkNodeCreationId ||
            router.Connected != connected)
        {
            throw new Exception("Router 成员与实际连接状态不一致。");
        }
    }
}
