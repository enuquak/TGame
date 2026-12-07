using Google.Protobuf;
using TGame;
using TGame.Server.Engine;

internal sealed class MemoryWorldCheckpoints : IWorldCheckpointStore
{
    private readonly Dictionary<(string World, string Slot), WorldCheckpoint> records = [];
    internal bool LoseNextAck { get; set; }

    public Task<WorldCheckpoint> OpenAsync(SceneDefinition world, string slot, ByteString initial, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        lock (records)
        {
            var key = (world.Name, slot);
            var next = records.TryGetValue(key, out var old)
                ? old with { Version = old.Version + 1 } : new WorldCheckpoint(0, initial);
            records[key] = next;
            return Task.FromResult(next);
        }
    }

    public Task<WorldCheckpoint> CommitAsync(SceneDefinition world, string slot, WorldCheckpoint previous, ByteString next,
        CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        lock (records)
        {
            var key = (world.Name, slot);
            var saved = records[key];
            var write = new WorldCheckpoint(previous.Version + 1, next);
            if (saved != previous && saved != write)
            {
                throw new IOException("世界存档版本过期。");
            }
            records[key] = write;
            if (LoseNextAck)
            {
                LoseNextAck = false;
                throw new IOException("模拟持久键写入后丢回执。");
            }
            return Task.FromResult(write);
        }
    }
}
