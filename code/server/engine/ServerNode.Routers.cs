using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public partial class ServerNode : IEntityRouters
{
    private PeerIdentity[] discoveredRouters = [];
    private RouterSnapshot routerSnapshot = new([]);

    public RouterSnapshot Snapshot => Volatile.Read(ref routerSnapshot);

    public ProcessType Type => process.Type;

    internal PeerIdentity[] ConnectedPeers(ProcessType type) =>
        links.Values.Where(link => ServerProcess.Parse(link.Peer).Type == type)
            .Select(link => new PeerIdentity(link.Peer, link.Generation)).ToArray();

    internal PeerIdentity SelectRouter()
    {
        var router = Snapshot.Members.FirstOrDefault(member => member.Connected);
        return router?.Peer ?? throw new RpcException(new Status(StatusCode.Unavailable, "No connected RouterSvr."));
    }

    public bool IfCurrent(RouterSnapshot snapshot, Action action)
    {
        lock (linkChanges)
        {
            if (!ReferenceEquals(snapshot, routerSnapshot))
            {
                return false;
            }

            action();
            return true;
        }
    }

    public Task RegisterAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop) =>
        CallMemberAsync<Empty>(router, new EntityRegistration { EntityId = entityId, RegistrationId = registrationId }, stop);

    public Task WithdrawAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop) =>
        CallMemberAsync<Empty>(router, new EntityWithdrawal { EntityId = entityId, RegistrationId = registrationId }, stop);

    internal Task<T> CallMemberAsync<T>(PeerIdentity peer, IMessage message, CancellationToken stop)
        where T : IMessage<T>, new()
    {
        stop.ThrowIfCancellationRequested();
        if (!links.TryGetValue(peer.Name, out var link) || link.Generation != peer.Generation)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"No connection to the current instance of {peer.Name}."));
        }

        return link.CallAsync<T>(message, ids.GenId(), stop);
    }

    internal void UpdateRouterMembership(IReadOnlyList<DiscoveredProcess> snapshot)
    {
        var members = snapshot.Where(member => member.Process.Type == ProcessType.RouterSvr)
            .Select(member => new PeerIdentity(member.Process.Name, member.Generation))
            .OrderBy(member => member.Name, StringComparer.Ordinal)
            .ToArray();
        lock (linkChanges)
        {
            discoveredRouters = members;
            RefreshRouterConnections();
        }
    }

    // 调用方持有 linkChanges。只有 ZooKeeper 的发现快照才能改变成员名单。
    private void RefreshRouterConnections()
    {
        var members = discoveredRouters.Select(peer =>
        {
            var connected = links.TryGetValue(peer.Name, out var link) && link.Generation == peer.Generation;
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
