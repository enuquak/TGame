using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed partial class EntityManager
{
    private sealed record Withdrawal(PeerIdentity Router, string EntityId, string RegistrationId);

    public Task<T> CreateAsync<T>(Func<string, T> factory, CancellationToken stop = default) where T : EntityBase
    {
        return logicThread.InvokeAsync(async () =>
        {
            var entity = BeginCreation(factory);
            var pending = pendingEntities[entity.Id];
            var attempted = new HashSet<PeerIdentity>();
            try
            {
                await entity.OnInitializeAsync(stop);
                await RegisterAndActivateAsync(pending, attempted, stop);
                return entity;
            }
            catch
            {
                StopCreation(entity);
                foreach (var router in attempted)
                {
                    var withdrawal = new Withdrawal(router, entity.Id, pending.RegistrationId);
                    if (!await TryWithdrawAsync(withdrawal, CancellationToken.None))
                    {
                        pendingWithdrawals.Add(withdrawal);
                        withdrawalsChanged.TrySetResult();
                    }
                }

                throw;
            }
        }, stop);
    }

    private async Task RegisterAndActivateAsync(ManagedEntity pending, HashSet<PeerIdentity> attempted, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var snapshot = serverNode.Routers;
            if (snapshot.Members.Count == 0)
            {
                throw new InvalidOperationException("Entity creation requires at least one RouterSvr.");
            }

            foreach (var member in snapshot.Members)
            {
                if (snapshot.Changed.IsCompleted)
                {
                    break;
                }

                if (!member.Connected || pending.ConfirmedRouters.Contains(member.Peer))
                {
                    continue;
                }

                // 请求可能已生效但未收到回包，发出前就要记下撤销目标。
                attempted.Add(member.Peer);
                await RegisterOnRouterAsync(pending, member.Peer, stop);
            }

            if (!snapshot.Members.All(member => member.Connected && pending.ConfirmedRouters.Contains(member.Peer)))
            {
                await snapshot.Changed.WaitAsync(stop);
                continue;
            }

            if (serverNode.TryUseRouters(snapshot, () =>
            {
                stop.ThrowIfCancellationRequested();
                Activate(pending.Entity);
            }))
            {
                return;
            }
        }
    }

    private async Task RegisterOnRouterAsync(ManagedEntity entry, PeerIdentity router, CancellationToken stop)
    {
        var request = new EntityRegistration { EntityId = entry.Entity.Id, RegistrationId = entry.RegistrationId };
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            var reply = serverNode.CallPeerAsync<Empty>(router, request, attempt.Token);
            while (!reply.IsCompleted)
            {
                var snapshot = serverNode.Routers;
                if (!snapshot.IsConnected(router))
                {
                    attempt.Cancel();
                    break;
                }

                await Task.WhenAny(reply, snapshot.Changed);
            }

            await reply;
            entry.ConfirmedRouters.Add(router);
        }
        catch (Exception error) when (!stop.IsCancellationRequested &&
            (attempt.IsCancellationRequested || !serverNode.Routers.IsConnected(router)) &&
            error is OperationCanceledException or IOException or RpcException or TimeoutException)
        {
            // 成员变化中断本次请求，调用方按最新快照继续。
        }
    }

    private async Task<bool> TryWithdrawAsync(Withdrawal withdrawal, CancellationToken stop)
    {
        var member = serverNode.Routers.Members.FirstOrDefault(member => member.Peer == withdrawal.Router);
        if (member is null)
        {
            // 原进程已退出，无需向同名的新进程撤销。
            return true;
        }

        if (!member.Connected)
        {
            return false;
        }

        var request = new EntityWithdrawal { EntityId = withdrawal.EntityId, RegistrationId = withdrawal.RegistrationId };
        try
        {
            await serverNode.CallPeerAsync<Empty>(member.Peer, request, stop);
            return true;
        }
        catch (Exception error) when (!stop.IsCancellationRequested && error is IOException or RpcException or TimeoutException)
        {
            return false;
        }
    }
}
