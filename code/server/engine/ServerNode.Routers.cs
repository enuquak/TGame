using TGame;

namespace TGame.Server.Engine;

internal sealed record RouterMember(PeerIdentity Peer, bool Connected);

internal sealed class RouterSnapshot(RouterMember[] members)
{
    private readonly TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal IReadOnlyList<RouterMember> Members { get; } = Array.AsReadOnly(members);
    internal Task Changed => changed.Task;

    internal bool IsConnected(PeerIdentity peer) => Members.Any(member => member.Peer == peer && member.Connected);

    internal void SignalChange() => changed.TrySetResult();
}

public partial class ServerNode
{
    private RouterSnapshot routerSnapshot = new([]);

    internal RouterSnapshot Routers => Volatile.Read(ref routerSnapshot);

    // 最后一次确认到达后，检查成员和激活实体必须在同一个临界区完成。
    internal bool TryUseRouters(RouterSnapshot expected, Action action)
    {
        lock (linkChanges)
        {
            if (!ReferenceEquals(expected, routerSnapshot))
            {
                return false;
            }

            action();
            return true;
        }
    }

    internal void UpdateRouterMembership(IEnumerable<DiscoveredProcess> processes)
    {
        if (!configuration.Dials(process.Type, ProcessType.RouterSvr))
        {
            return;
        }

        var routers = processes.Where(peer => peer.Process.Type == ProcessType.RouterSvr);
        var ordered = routers.OrderBy(peer => peer.Process.ChannelId);
        var identities = ordered.Select(peer => new PeerIdentity(peer.Process, peer.ZkNodeCreationId));
        lock (linkChanges)
        {
            RefreshRouters(identities);
        }
    }

    // 调用方持有 linkChanges。断线只改变连接状态，成员的增删由进程发现决定。
    private void RefreshRouterConnection(PeerLink link)
    {
        if (link.Peer.Type == ProcessType.RouterSvr)
        {
            RefreshRouters(routerSnapshot.Members.Select(member => member.Peer));
        }
    }

    private void RefreshRouters(IEnumerable<PeerIdentity> identities)
    {
        var members = identities.Select(peer =>
        {
            var connected = links.TryGetValue(peer.Process, out var link) && link.Identity == peer;
            return new RouterMember(peer, connected);
        }).ToArray();
        if (members.SequenceEqual(routerSnapshot.Members))
        {
            return;
        }

        var previous = routerSnapshot;
        Volatile.Write(ref routerSnapshot, new RouterSnapshot(members));
        previous.SignalChange();
    }
}
