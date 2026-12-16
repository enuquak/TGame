using Grpc.Core;

namespace TGame.Server.Engine;

public sealed partial class EntityManager
{
    private static readonly TimeSpan RegistrationRetryInterval = TimeSpan.FromSeconds(1);
    private readonly HashSet<Withdrawal> pendingWithdrawals = [];
    private TaskCompletionSource withdrawalsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task MaintainRegistrationsAsync(CancellationToken stop)
    {
        return logicThread.InvokeAsync(async () =>
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                if (withdrawalsChanged.Task.IsCompleted)
                {
                    withdrawalsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                var snapshot = serverNode.Routers;
                var retryWithdrawals = await RetryWithdrawalsAsync(snapshot, stop);
                var retryRegistrations = await RegisterActiveEntitiesAsync(snapshot, stop);

                // 断线等成员状态变化，在线请求失败才需要定时重试。
                var wait = Timeout.InfiniteTimeSpan;
                if (retryWithdrawals || retryRegistrations)
                {
                    wait = RegistrationRetryInterval;
                }

                using var delay = CancellationTokenSource.CreateLinkedTokenSource(stop);
                await Task.WhenAny(snapshot.Changed, withdrawalsChanged.Task, Task.Delay(wait, delay.Token));
                delay.Cancel();
            }
        }, stop);
    }

    private async Task<bool> RetryWithdrawalsAsync(RouterSnapshot snapshot, CancellationToken stop)
    {
        var retry = false;
        foreach (var withdrawal in pendingWithdrawals.ToArray())
        {
            stop.ThrowIfCancellationRequested();
            if (await TryWithdrawAsync(withdrawal, stop))
            {
                pendingWithdrawals.Remove(withdrawal);
            }
            else if (snapshot.IsConnected(withdrawal.Router))
            {
                retry = true;
            }
        }

        return retry;
    }

    private async Task<bool> RegisterActiveEntitiesAsync(RouterSnapshot snapshot, CancellationToken stop)
    {
        var retry = false;
        var members = snapshot.Members.Select(member => member.Peer).ToHashSet();
        // 等待 RPC 时逻辑线程可以继续激活其他实体，不能跨 await 枚举活跃字典。
        foreach (var entry in activeEntities.Values.ToArray())
        {
            stop.ThrowIfCancellationRequested();
            if (snapshot.Changed.IsCompleted)
            {
                break;
            }

            entry.ConfirmedRouters.IntersectWith(members);
            foreach (var member in snapshot.Members)
            {
                if (snapshot.Changed.IsCompleted)
                {
                    return retry;
                }

                if (!member.Connected || entry.ConfirmedRouters.Contains(member.Peer))
                {
                    continue;
                }

                try
                {
                    await RegisterOnRouterAsync(entry, member.Peer, stop);
                }
                catch (Exception error) when (!stop.IsCancellationRequested && error is IOException or RpcException or TimeoutException)
                {
                    retry = true;
                }
            }
        }

        return retry;
    }
}
