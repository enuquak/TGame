namespace TGame.Server.Engine;

internal sealed class NoEntityRouterException() : InvalidOperationException("Entity creation requires at least one RouterSvr.");

public sealed partial class EntityManager
{
    // 以下集合只在逻辑线程读写。确认按进程代际保存，重用实例名不会继承旧确认。
    private sealed record Registration(string EntityId, string RegistrationId)
    {
        internal HashSet<PeerIdentity> Confirmed { get; } = [];
        internal HashSet<PeerIdentity> Attempted { get; } = [];
        internal CancellationTokenSource? BackfillStop { get; set; }
        internal Task? Backfill { get; set; }
    }

    private sealed record Withdrawal(Registration Registration, PeerIdentity Peer);

    private readonly Dictionary<string, Registration> activeRegistrations = new(StringComparer.Ordinal);
    private readonly HashSet<Withdrawal> pendingWithdrawals = [];
    private CancellationToken registrationLifetime;
    private TaskCompletionSource withdrawalsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<T> CreateAsync<T>(Func<string, T> factory, CancellationToken stop = default) where T : EntityBase
    {
        return CreateRegisteredAsync(() => BeginCreation(factory), (entity, token) => entity.OnInitializeAsync(token), stop);
    }

    public Task<T> CreateWithIdAsync<T>(string entityId, Func<string, T> factory, CancellationToken stop = default)
        where T : EntityBase
    {
        return CreateRegisteredAsync(() => BeginWithId(entityId, factory), (entity, token) => entity.OnInitializeAsync(token), stop);
    }

    public Task<T> LoadAsync<T>(string entityId, Func<string, T> factory, CancellationToken stop = default)
        where T : EntityBase, IPersistentEntity
    {
        return CreateRegisteredAsync(() => BeginWithId(entityId, factory), async (entity, token) =>
        {
            await entity.Archive.LoadAsync(token);
            entity.OnRestored();
        }, stop);
    }

    private Task<T> CreateRegisteredAsync<T>(Func<T> begin, Func<T, CancellationToken, Task> prepare, CancellationToken stop)
        where T : EntityBase
    {
        return logic.InvokeAsync(async () =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, creationLifetime);
            var token = lifetime.Token;
            token.ThrowIfCancellationRequested();
            var registrationId = ids.GenId();
            var entity = begin();
            var registration = new Registration(entity.Id, registrationId);
            try
            {
                await prepare(entity, token);
                await RegisterAndActivateAsync(entity, registration, token);
                return entity;
            }
            catch
            {
                Abort(entity);
                await RollbackAsync(registration, registration.Attempted);
                throw;
            }
        }, stop);
    }

    private async Task RegisterAndActivateAsync(EntityBase entity, Registration registration, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var snapshot = routers.Snapshot;
            if (snapshot.Members.Count == 0)
            {
                throw new NoEntityRouterException();
            }

            foreach (var member in snapshot.Members)
            {
                if (snapshot.Changed.IsCompleted)
                {
                    break;
                }

                if (!member.Connected || registration.Confirmed.Contains(member.Peer))
                {
                    continue;
                }

                // 远端可能已登记但确认丢失，发送前即计入补偿范围。
                registration.Attempted.Add(member.Peer);
                await RegisterCurrentMemberAsync(registration, member.Peer, snapshot, stop);
            }

            if (snapshot.Members.All(member => member.Connected && registration.Confirmed.Contains(member.Peer)))
            {
                if (routers.IfCurrent(snapshot, () =>
                {
                    stop.ThrowIfCancellationRequested();
                    Activate(entity);
                    activeRegistrations.Add(entity.Id, registration);
                }))
                {
                    return;
                }

                continue;
            }

            await snapshot.Changed.WaitAsync(stop);
        }
    }

    private async Task RegisterCurrentMemberAsync(Registration registration, PeerIdentity peer,
        RouterSnapshot snapshot, CancellationToken stop)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            var request = routers.RegisterAsync(peer, registration.EntityId, registration.RegistrationId, attempt.Token);
            while (!request.IsCompleted)
            {
                await Task.WhenAny(request, snapshot.Changed);
                if (request.IsCompleted)
                {
                    break;
                }

                snapshot = routers.Snapshot;
                if (!snapshot.Members.Any(member => member.Peer == peer && member.Connected))
                {
                    // 取消旧连接的在途请求并收尾，再按最新成员继续登记。
                    attempt.Cancel();
                    break;
                }
            }

            await request;
            registration.Confirmed.Add(peer);
        }
        catch (Exception) when (!stop.IsCancellationRequested &&
            (attempt.IsCancellationRequested || !routers.Snapshot.Members.Any(member => member.Peer == peer && member.Connected)))
        {
            // 成员离开或连接变化。下一轮按新快照重新检查。
        }
    }

    private async Task RollbackAsync(Registration registration, HashSet<PeerIdentity> attempted)
    {
        foreach (var peer in attempted)
        {
            var withdrawal = new Withdrawal(registration, peer);
            if (!await TryWithdrawAsync(withdrawal, CancellationToken.None))
            {
                pendingWithdrawals.Add(withdrawal);
                withdrawalsChanged.TrySetResult();
            }
        }
    }

    private async Task WithdrawRegistrationAsync(string entityId)
    {
        if (!activeRegistrations.Remove(entityId, out var registration))
        {
            return;
        }

        if (registration.Backfill is { } backfill)
        {
            registration.BackfillStop!.Cancel();
            try
            {
                await backfill;
            }
            catch (Exception)
            {
                // 该次登记即使没有收到确认，也在下面的撤销范围内。
            }
        }

        var remaining = registration.Attempted;
        while (remaining.Count > 0)
        {
            registrationLifetime.ThrowIfCancellationRequested();
            var snapshot = routers.Snapshot;
            var retry = false;
            foreach (var peer in remaining.ToArray())
            {
                if (await TryWithdrawAsync(new Withdrawal(registration, peer), registrationLifetime))
                {
                    remaining.Remove(peer);
                }
                else if (snapshot.Members.Any(member => member.Peer == peer && member.Connected))
                {
                    retry = true;
                }
            }

            if (remaining.Count > 0)
            {
                if (retry)
                {
                    await Task.WhenAny(snapshot.Changed, Task.Delay(TimeSpan.FromSeconds(1), registrationLifetime));
                }
                else
                {
                    await snapshot.Changed.WaitAsync(registrationLifetime);
                }
            }
        }
    }

    private async Task<bool> TryWithdrawAsync(Withdrawal withdrawal, CancellationToken stop)
    {
        var member = routers.Snapshot.Members.FirstOrDefault(member => member.Peer == withdrawal.Peer);
        if (member is null)
        {
            // 该进程代际已离开，其内存中的登记随之失效。
            return true;
        }

        if (!member.Connected)
        {
            return false;
        }

        var registration = withdrawal.Registration;
        try
        {
            await routers.WithdrawAsync(member.Peer, registration.EntityId, registration.RegistrationId, stop);
            return true;
        }
        catch (Exception) when (!stop.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task MaintainRegistrationsAsync(CancellationToken stop)
    {
        return logic.InvokeAsync(async () =>
        {
            registrationLifetime = stop;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                if (withdrawalsChanged.Task.IsCompleted)
                {
                    withdrawalsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                var snapshot = routers.Snapshot;
                var retry = false;
                foreach (var withdrawal in pendingWithdrawals.ToArray())
                {
                    if (await TryWithdrawAsync(withdrawal, stop))
                    {
                        pendingWithdrawals.Remove(withdrawal);
                    }
                    else if (snapshot.Members.Any(member => member.Peer == withdrawal.Peer && member.Connected))
                    {
                        retry = true;
                    }
                }

                var currentPeers = snapshot.Members.Select(member => member.Peer).ToHashSet();
                foreach (var registration in activeRegistrations.Values.ToArray())
                {
                    if (snapshot.Changed.IsCompleted)
                    {
                        break;
                    }

                    registration.Confirmed.IntersectWith(currentPeers);
                    registration.Attempted.IntersectWith(currentPeers);
                    foreach (var member in snapshot.Members)
                    {
                        if (snapshot.Changed.IsCompleted ||
                            !ReferenceEquals(activeRegistrations.GetValueOrDefault(registration.EntityId), registration))
                        {
                            break;
                        }

                        if (!member.Connected || registration.Confirmed.Contains(member.Peer))
                        {
                            continue;
                        }

                        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        registration.Attempted.Add(member.Peer);
                        registration.BackfillStop = cancellation;
                        try
                        {
                            registration.Backfill = RegisterCurrentMemberAsync(registration, member.Peer, snapshot, cancellation.Token);
                            await registration.Backfill;
                        }
                        catch (Exception) when (!stop.IsCancellationRequested)
                        {
                            retry = true;
                        }
                        finally
                        {
                            registration.Backfill = null;
                            registration.BackfillStop = null;
                        }
                    }
                }

                // 离线成员由拓扑变化唤醒。在线 RPC 失败也要重试，即使成员快照一直稳定。
                using var delay = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var interval = retry ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan;
                await Task.WhenAny(snapshot.Changed, withdrawalsChanged.Task, Task.Delay(interval, delay.Token));
                delay.Cancel();
            }
        }, stop);
    }
}
