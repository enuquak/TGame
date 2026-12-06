using System.Globalization;
using System.Text;
using org.apache.zookeeper;

namespace TGame.Server.Engine;

public sealed partial class ZooKeeperProxy : IServerTimeSource
{
    private readonly Changed clockChanged = new();
    private volatile bool clockNodesReady;
    private string ClockOffsetPath => options.DiscoveryRoot + "/clock-offset-ticks";
    private string ClockSamplePath => options.DiscoveryRoot + "/clock-sample";

    public async Task InitializeServerClockAsync(ServerClock clock, CancellationToken stop)
    {
        _ = Process;
        await EnsureClockNodesAsync(stop).ConfigureAwait(false);
        await ApplyClockSnapshotAsync(clock, stop).ConfigureAwait(false);
    }

    public async Task WatchServerClockAsync(ServerClock clock, CancellationToken stop)
    {
        while (true)
        {
            await clockChanged.WaitAsync(stop).ConfigureAwait(false);
            await ApplyClockSnapshotAsync(clock, stop).ConfigureAwait(false);
        }
    }

    private async Task ApplyClockSnapshotAsync(ServerClock clock, CancellationToken stop)
    {
        // 读取快照与挂下一次数据 watch 是同一个 ZK 请求，启动期间到达的通知也会留在队列中。
        var snapshot = await ReadClockOffsetAsync(clockChanged, stop).ConfigureAwait(false);
        clock.ApplyOffset(snapshot.Offset);
    }

    public async Task<long> ReadServerUnixMsAsync(CancellationToken stop)
    {
        try
        {
            var sample = await ReadClockSampleAsync(stop).ConfigureAwait(false);
            return ServerUtc(sample.PhysicalUtc, sample.Offset).ToUnixTimeMilliseconds();
        }
        catch (KeeperException.NoNodeException error)
        {
            throw new InvalidDataException("A persistent clock node is missing.", error);
        }
        catch (Exception error) when (error is KeeperException or InvalidOperationException)
        {
            throw new IOException("The ZooKeeper server time source is unavailable.", error);
        }
    }

    private async Task<(DateTimeOffset PhysicalUtc, TimeSpan Offset, int Version)> ReadClockSampleAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        _ = Process;
        await EnsureClockNodesAsync(stop).ConfigureAwait(false);
        while (true)
        {
            var snapshot = await ReadClockOffsetAsync(null, stop).ConfigureAwait(false);
            try
            {
                // 版本核对与取时在同一个事务内。直接用本次回执，其他采样不会覆盖它。
                var results = await Client.multiAsync([
                    Op.check(ClockOffsetPath, snapshot.Version),
                    Op.setData(ClockSamplePath, [], -1)
                ]).WaitAsync(stop).ConfigureAwait(false);
                session.CheckActive();
                var stat = ((OpResult.SetDataResult)results[1]).getStat();
                if (stat.getEphemeralOwner() != 0)
                {
                    throw new InvalidDataException($"Clock sample at {ClockSamplePath} must be persistent.");
                }
                return (DateTimeOffset.FromUnixTimeMilliseconds(stat.getMtime()), snapshot.Offset, snapshot.Version);
            }
            catch (KeeperException.BadVersionException)
            {
                // GM 已经修改偏移，按新版本重读并重新采样。
            }
        }
    }

    public async Task<TimeSpan> ManageServerClockAsync(DateTimeOffset? targetUtc, CancellationToken stop)
    {
        var receipt = await ManageServerClockWithReceiptAsync(targetUtc, stop).ConfigureAwait(false);
        return receipt.Offset;
    }

    // 查询回执采用采样时刻，调时回执采用成功提交的时刻。
    public async Task<(DateTimeOffset Utc, TimeSpan Offset)> ManageServerClockWithReceiptAsync(
        DateTimeOffset? targetUtc, CancellationToken stop)
    {
        if (Process.Type != ProcessType.GMSvr)
        {
            throw new UnauthorizedAccessException($"Only a claimed {nameof(ProcessType.GMSvr)} can run the time command.");
        }

        while (true)
        {
            var snapshot = await ReadClockSampleAsync(stop).ConfigureAwait(false);
            if (targetUtc is not { } target)
            {
                return (ServerUtc(snapshot.PhysicalUtc, snapshot.Offset), snapshot.Offset);
            }

            var offset = target - snapshot.PhysicalUtc;
            if (offset < snapshot.Offset)
            {
                throw new ArgumentOutOfRangeException(nameof(targetUtc), "Cannot set server time to the past.");
            }

            stop.ThrowIfCancellationRequested();
            var data = Encoding.UTF8.GetBytes(offset.Ticks.ToString(CultureInfo.InvariantCulture));
            try
            {
                var stat = await Client.setDataAsync(ClockOffsetPath, data, snapshot.Version).WaitAsync(stop).ConfigureAwait(false);
                session.CheckActive();
                var committedUtc = DateTimeOffset.FromUnixTimeMilliseconds(stat.getMtime());
                return (ServerUtc(committedUtc, offset), offset);
            }
            catch (KeeperException.BadVersionException)
            {
                // 另一位 GM 已提交。重新取版本和物理时间，仍然向前时才可写入。
            }
        }
    }

    private static DateTimeOffset ServerUtc(DateTimeOffset physicalUtc, TimeSpan offset)
    {
        long ticks = Math.Min(DateTime.MaxValue.Ticks, physicalUtc.UtcTicks + offset.Ticks);
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    private async Task EnsureClockNodesAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (clockNodesReady)
        {
            return;
        }

        await EnsureClockNodeAsync(ClockOffsetPath, "0"u8.ToArray(), stop).ConfigureAwait(false);
        await EnsureClockNodeAsync(ClockSamplePath, [], stop).ConfigureAwait(false);
        clockNodesReady = true;
    }

    private async Task EnsureClockNodeAsync(string path, byte[] data, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        try
        {
            await Client.createAsync(path, data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT)
                .WaitAsync(stop).ConfigureAwait(false);
        }
        catch (KeeperException.NodeExistsException)
        {
            // 冷启动可并发，旧数字节点的偏移和版本都保留。
        }
    }

    private async Task<(TimeSpan Offset, int Version)> ReadClockOffsetAsync(Watcher? watcher, CancellationToken stop)
    {
        session.CheckActive();
        stop.ThrowIfCancellationRequested();
        var record = await Client.getDataAsync(ClockOffsetPath, watcher).WaitAsync(stop).ConfigureAwait(false);
        session.CheckActive();
        if (record.Stat.getEphemeralOwner() != 0 ||
            record.Stat.getVersion() < 0 ||
            !long.TryParse(record.Data, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
            ticks > DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException($"Invalid persistent clock offset at {ClockOffsetPath}.");
        }

        return (TimeSpan.FromTicks(ticks), record.Stat.getVersion());
    }
}
