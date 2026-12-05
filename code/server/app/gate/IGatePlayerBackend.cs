using TGame.Server.Engine;

namespace TGame.Server.Gate;

public sealed record GateLogin(Guid SessionId, PeerIdentity LoginHost);
public sealed record GateRole(string Id, string Name);
public sealed record GateAccount(string AccountId, IReadOnlyList<GateRole> Roles);
public sealed record GatePlayer(string RoleId, string BaseId, string SoulId, PeerIdentity BaseHost);
public sealed record GateDestination(string SceneId, long Version, SceneKind Kind, string Name, PeerIdentity SceneHost);

// SessionId 由 Gate 分配。RPC 失败用 RpcException 表达，只有状态码可以发给浏览器。
public interface IGatePlayerBackend
{
    Task<GateLogin> OpenLoginAsync(Guid sessionId, CancellationToken stop);
    Task<string> RegisterAsync(GateLogin login, string name, string password, string requestId, CancellationToken stop);
    Task<GateAccount> LoginAsync(GateLogin login, string name, string password, CancellationToken stop);
    Task<GateRole> CreateRoleAsync(GateLogin login, string accountId, string name, string requestId, CancellationToken stop);

    // 校验角色归属、创建或加载 Player，确认 Account 已开始卸载后才可返回。
    // (SessionId, RoleId) 重试须返回同一移交结果，即使 Account 已卸载。
    Task<GatePlayer> HandoffAfterUnloadStartedAsync(GateLogin login, string accountId, string roleId, CancellationToken stop);
    Task<GateDestination> EnterWorldAsync(Guid sessionId, GatePlayer player, CancellationToken stop);

    // 按 SessionId 回收所属 Login、Base 和场景资源，包括上游已完成但 Gate 未收到回执的操作。
    // 后端应幂等关闭，并拒绝迟到的旧会话写入。
    Task CloseSessionAsync(Guid sessionId, CancellationToken stop);
}
