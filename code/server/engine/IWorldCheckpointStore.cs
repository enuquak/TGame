using Google.Protobuf;

namespace TGame.Server.Engine;

public sealed record WorldCheckpoint(int Version, ByteString Data);

public interface IWorldCheckpointStore
{
    // 按世界定义名和槽位接管持久快照。每次打开都使上一个入口的写版本失效。
    Task<WorldCheckpoint> OpenAsync(SceneDefinition world, string slot, ByteString initial, CancellationToken stop);
    Task<WorldCheckpoint> CommitAsync(SceneDefinition world, string slot, WorldCheckpoint previous, ByteString next,
        CancellationToken stop);
}
