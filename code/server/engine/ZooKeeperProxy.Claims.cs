using org.apache.zookeeper;

namespace TGame.Server.Engine;

public sealed partial class ZooKeeperProxy
{
    internal ProcessClaims Claims { get; }

    // 一次 Watch 对应一份占号记录。旧回调只使自己的记录失效。
    internal sealed class ProcessClaim(ProcessClaims owner, ServerProcess peer) : Watcher
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Ready => ready.Task;
        internal Task Changed => changed.Task;
        internal long? ZkNodeCreationId { get; private set; }

        internal void Publish(long zkNodeCreationId)
        {
            ZkNodeCreationId = zkNodeCreationId;
            ready.TrySetResult();
        }

        public override Task process(WatchedEvent evt)
        {
            if (evt.get_Type() != Event.EventType.None)
            {
                Invalidate();
            }

            return Task.CompletedTask;
        }

        internal void Invalidate()
        {
            lock (owner.SyncRoot)
            {
                if (changed.TrySetResult())
                {
                    owner.Remove(peer, this);
                    ready.TrySetResult();
                }
            }
        }
    }

    internal sealed class ProcessClaims(ZooKeeperSession session,
        Func<ServerProcess, ProcessClaim?, CancellationToken, Task<long?>> read)
    {
        private readonly Dictionary<ServerProcess, ProcessClaim> claims = [];

        // 登记表提交前在同一把锁下复核占号，避免 Watch 恰好在核验和写入之间生效。
        internal Lock SyncRoot { get; } = new();
        internal Task SessionLost => session.Lost.Task;

        internal void CheckActive(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (SessionLost.IsCompleted)
            {
                throw new IOException("The ZooKeeper session was lost.");
            }

            session.CheckActive();
        }

        internal void Remove(ServerProcess process, ProcessClaim claim)
        {
            if (claims.GetValueOrDefault(process) == claim)
            {
                claims.Remove(process);
            }
        }

        internal async ValueTask<ProcessClaim?> GetAsync(ServerProcess process, bool refresh, CancellationToken stop)
        {
            while (true)
            {
                ProcessClaim? claim;
                var installWatch = false;
                lock (SyncRoot)
                {
                    CheckActive(stop);
                    claim = claims.GetValueOrDefault(process);
                    if (!refresh && claim?.ZkNodeCreationId is not null)
                    {
                        return claim;
                    }

                    // 握手和接管不能复用尚未完成的旧读取，先结束旧 Watch 再单独核验。
                    if (claim is null || (refresh && claim.ZkNodeCreationId is null))
                    {
                        claim?.Invalidate();
                        claim = new ProcessClaim(this, process);
                        claims.Add(process, claim);
                        installWatch = true;
                    }
                }

                if (!installWatch && !refresh)
                {
                    // 同一进程的其他请求只等这次重读，取消等待不会取消其他请求。
                    await claim.Ready.WaitAsync(stop).ConfigureAwait(false);
                    continue;
                }

                var id = await ReadAsync(process, claim, installWatch, stop).ConfigureAwait(false);
                lock (SyncRoot)
                {
                    if (claim.Changed.IsCompleted)
                    {
                        // 后发的核验已经取代本次读取。复用后发结果，避免两次核验互相作废。
                        refresh = false;
                        continue;
                    }

                    if (id is null)
                    {
                        claim.Invalidate();
                        return null;
                    }

                    if (installWatch)
                    {
                        claim.Publish(id.Value);
                        return claim;
                    }

                    if (claim.ZkNodeCreationId == id)
                    {
                        return claim;
                    }

                    if (id < claim.ZkNodeCreationId)
                    {
                        throw new IOException($"Stale ZooKeeper claim for {process.Name}.");
                    }

                    // 主动复核先看到重建，重新读取并为新节点安装 Watch。
                    claim.Invalidate();
                    refresh = false;
                }
            }
        }

        private async Task<long?> ReadAsync(ServerProcess process, ProcessClaim claim, bool installWatch,
            CancellationToken stop)
        {
            try
            {
                var id = await read(process, installWatch ? claim : null, stop).ConfigureAwait(false);
                CheckActive(stop);
                return id;
            }
            catch (Exception error) when (error is KeeperException ||
                error is InvalidOperationException && SessionLost.IsCompleted)
            {
                claim.Invalidate();
                throw new IOException($"Cannot verify the ZooKeeper claim for {process.Name}.", error);
            }
            catch
            {
                // 取消主动复核不影响已有 Watch。首次读取失败则唤醒等待者重新核验。
                if (installWatch || !stop.IsCancellationRequested)
                {
                    claim.Invalidate();
                }

                throw;
            }
        }
    }
}
