namespace TGame.Server.Engine;

public interface IServerTimeSource
{
    /// <summary>从 ZooKeeper 的同一笔采样读取当前游戏 UTC 毫秒。</summary>
    Task<long> ReadServerUnixMsAsync(CancellationToken stop);
}
