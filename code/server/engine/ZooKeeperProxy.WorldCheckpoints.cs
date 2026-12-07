using System.Text;
using Google.Protobuf;
using org.apache.zookeeper;

namespace TGame.Server.Engine;

public sealed partial class ZooKeeperProxy : IWorldCheckpointStore
{
    private string CheckpointPath(SceneDefinition world, string slot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slot);
        if (world.Kind != SceneKind.World || Process.Name != world.Host || Process.Type != ProcessType.SceneSvr)
        {
            throw new InvalidOperationException("Only the configured world host may write its checkpoint.");
        }

        static string Segment(string name) => Convert.ToHexString(Encoding.UTF8.GetBytes(name));
        return $"{options.DiscoveryRoot}/world-state/{Segment(world.Name)}/{Segment(slot)}";
    }

    public async Task<WorldCheckpoint> OpenAsync(SceneDefinition world, string slot, ByteString initial, CancellationToken stop)
    {
        var path = CheckpointPath(world, slot);
        await EnsurePathAsync(path[..path.LastIndexOf('/')], stop).ConfigureAwait(false);
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                var saved = await ReadCheckpointAsync(path, stop).ConfigureAwait(false);
                // 原样 CAS 增版。即使新入口暂时只读，旧入口的迟到请求也已被封禁。
                var stat = await Client.setDataAsync(path, saved.Data.ToByteArray(), saved.Version).WaitAsync(stop).ConfigureAwait(false);
                return new WorldCheckpoint(stat.getVersion(), saved.Data);
            }
            catch (KeeperException.NoNodeException)
            {
                try
                {
                    await Client.createAsync(path, initial.ToByteArray(), ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT)
                        .WaitAsync(stop).ConfigureAwait(false);
                    return new WorldCheckpoint(0, initial);
                }
                catch (KeeperException.NodeExistsException)
                {
                    // 另一入口已建立首档，下一轮读取它选定的逻辑身份。
                }
            }
            catch (KeeperException.BadVersionException)
            {
                // 接管期间旧入口刚完成一次写入，必须基于最新内容接管。
            }
        }
    }

    public async Task<WorldCheckpoint> CommitAsync(SceneDefinition world, string slot, WorldCheckpoint previous, ByteString next,
        CancellationToken stop)
    {
        var path = CheckpointPath(world, slot);
        if (previous.Data.Equals(next))
        {
            throw new ArgumentException("A checkpoint commit must change the payload.", nameof(next));
        }
        stop.ThrowIfCancellationRequested();
        try
        {
            try
            {
                var stat = await Client.setDataAsync(path, next.ToByteArray(), previous.Version).WaitAsync(stop).ConfigureAwait(false);
                return new WorldCheckpoint(stat.getVersion(), next);
            }
            catch (KeeperException.BadVersionException)
            {
                var found = await ReadCheckpointAsync(path, stop).ConfigureAwait(false);
                if (found.Version == checked(previous.Version + 1) && found.Data.Equals(next))
                {
                    // 原 CAS 成功但回包丢失。接管只会写入旧内容，不能冒充该次变更。
                    return found;
                }
                throw new IOException("World checkpoint was taken over by another scene entry.");
            }
        }
        catch (KeeperException error)
        {
            throw new IOException("ZooKeeper could not confirm the world checkpoint.", error);
        }
    }

    private async Task<WorldCheckpoint> ReadCheckpointAsync(string path, CancellationToken stop)
    {
        var node = await Client.getDataAsync(path).WaitAsync(stop).ConfigureAwait(false);
        session.CheckActive();
        if (node.Stat.getEphemeralOwner() != 0 || node.Stat.getVersion() < 0)
        {
            throw new InvalidDataException("Expected a versioned persistent world checkpoint.");
        }
        return new WorldCheckpoint(node.Stat.getVersion(), ByteString.CopyFrom(node.Data));
    }
}
