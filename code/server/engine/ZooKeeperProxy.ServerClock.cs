using System.Globalization;
using System.Text;
using org.apache.zookeeper;

namespace TGame.Server.Engine;

public sealed partial class ZooKeeperProxy
{
    private readonly Changed clockChanged = new();
    private string ClockOffsetPath => options.DiscoveryRoot + "/clock-offset-ticks";

    public async Task InitializeServerClockAsync(ServerClock clock, CancellationToken stop)
    {
        _ = Process;
        await EnsureClockOffsetAsync(stop).ConfigureAwait(false);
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

    // GM 查询持久偏移；给定目标时刻时，返回本次成功提交的偏移。
    public async Task<TimeSpan> ManageServerClockAsync(DateTimeOffset? targetUtc, CancellationToken stop)
    {
        if (Process.Type != ProcessType.GMSvr)
        {
            throw new UnauthorizedAccessException($"Only a claimed {nameof(ProcessType.GMSvr)} can run the time command.");
        }

        await EnsureClockOffsetAsync(stop).ConfigureAwait(false);
        while (true)
        {
            var snapshot = await ReadClockOffsetAsync(null, stop).ConfigureAwait(false);
            if (targetUtc is not { } target)
            {
                return snapshot.Offset;
            }

            var physicalUtc = DateTimeOffset.UtcNow;
            var offset = target - physicalUtc;
            if (offset < snapshot.Offset)
            {
                throw new ArgumentOutOfRangeException(nameof(targetUtc), "Cannot set server time to the past.");
            }

            stop.ThrowIfCancellationRequested();
            var data = Encoding.UTF8.GetBytes(offset.Ticks.ToString(CultureInfo.InvariantCulture));
            try
            {
                await Client.setDataAsync(ClockOffsetPath, data, snapshot.Version).WaitAsync(stop).ConfigureAwait(false);
                session.CheckActive();
                return offset;
            }
            catch (KeeperException.BadVersionException)
            {
                // 另一位 GM 已提交。重新取版本和物理时间，仍然向前时才可写入。
            }
        }
    }

    private async Task EnsureClockOffsetAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        try
        {
            await Client.createAsync(ClockOffsetPath, "0"u8.ToArray(), ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT)
                .WaitAsync(stop).ConfigureAwait(false);
        }
        catch (KeeperException.NodeExistsException)
        {
            // 首次启动的进程创建零偏移，后来者沿用已提交的值。
        }
    }

    private async Task<(TimeSpan Offset, int Version)> ReadClockOffsetAsync(Watcher? watcher, CancellationToken stop)
    {
        session.CheckActive();
        stop.ThrowIfCancellationRequested();
        var record = await Client.getDataAsync(ClockOffsetPath, watcher).WaitAsync(stop).ConfigureAwait(false);
        session.CheckActive();
        if (record.Stat.getEphemeralOwner() != 0 ||
            !long.TryParse(record.Data, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
            ticks > DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException($"Invalid persistent clock offset at {ClockOffsetPath}.");
        }

        return (TimeSpan.FromTicks(ticks), record.Stat.getVersion());
    }
}
