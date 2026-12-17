namespace TGame.Server.Engine;

// 同名进程重新占号后，即使地址没变，临时节点的创建事务 ID（czxid）也会改变。
public sealed record DiscoveredProcess(ServerProcess Process, string Address, long ZkNodeCreationId,
    long RecoveredOperationId = 0);
