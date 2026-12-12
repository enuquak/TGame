using System.Text.Json;
using System.Text.Json.Serialization;
using TGame.Server.Engine;

namespace TGame.Server.Gate;

public sealed record GateLogin(Guid SessionId, PeerIdentity LoginHost);
public sealed record GateRole(string Id, string Name);
public sealed record GateAccount(string AccountId, IReadOnlyList<GateRole> Roles);
public sealed record GatePlayer(string RoleId, string BaseId, string SoulId, PeerIdentity BaseHost);
public sealed record GateDestination(string SceneId, string Version, SceneKind Kind, string Name, PeerIdentity SceneHost)
{
    public string? YardOwner { get; init; }
    public IReadOnlyList<GridCell>? YardPlots { get; init; }
    public GridCell? YardExtent { get; init; }
    public IReadOnlySet<GridCell>? BlockedCells { get; init; }
    public GridCell? FarmPoint { get; init; }
    public GridCell? TravelPoint { get; init; }
    public int InteractionRadius { get; init; }
}
public sealed record GateSceneCall(Guid SessionId, GatePlayer Player, GateDestination Destination, long AfterFrame = 0);
public sealed record GateSceneEntity(string Id, string Kind, string Name, double X, double Y)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Business.DeepFishingSpot? DeepFishing { get; init; }
    public string? SpawnKey { get; init; }
    public bool WaveTarget { get; init; }
    public int? Hp { get; init; }
    public int? MaxHp { get; init; }
    public IReadOnlyDictionary<int, JsonElement>? Properties { get; init; }
}
public sealed partial record GateSnapshot(string SceneId, string Version, SceneKind Kind, string Name, string SelfId,
    IReadOnlyList<GateSceneEntity> Entities)
{
    public long Frame { get; init; }
    public long BaseFrame { get; init; }
    public IReadOnlyList<string> Removed { get; init; } = [];
    public long BlockId { get; init; }
    public long BlockEpoch { get; init; }
    public string? BlockHost { get; init; }
    public long LastSequence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Business.FishingFloat? Fishing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Raining { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MineFloor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Business.DockBoardMarker? DockBoard { get; init; }
    public IReadOnlyList<string> Deaths { get; init; } = [];
}
public sealed record GateMove(double Dx, double Dy, long Sequence, TimeSpan Elapsed);

// SessionId 由 Gate 分配。RPC 失败用 RpcException 表达，只有状态码可以发给浏览器。
public interface IGatePlayerBackend
{
    // 适配器持有 SessionId 到 Login/AccountSession 的映射，AccountId 是持久账号标识。
    Task<GateLogin> OpenLoginAsync(Guid sessionId, CancellationToken stop);
    // 注册和创建角色的 requestId 原样传给存储，重试返回首次提交的标识。
    Task<string> RegisterAsync(GateLogin login, string name, string password, string requestId, CancellationToken stop);
    Task<GateAccount> LoginAsync(GateLogin login, string name, string password, CancellationToken stop);
    Task<GateRole> CreateRoleAsync(GateLogin login, string accountId, string name, string requestId, CancellationToken stop);

    // 校验角色归属、创建或加载 Player，确认 Account 已开始卸载后才可返回。
    // (SessionId, RoleId) 重试须返回同一移交结果，即使 Account 已卸载。
    Task<GatePlayer> HandoffAfterUnloadStartedAsync(GateLogin login, string accountId, string roleId, CancellationToken stop);
    // 以 (SessionId, BaseId) 重试首次入场，恢复已提交的同一入场回执。
    Task<GateDestination> EnterWorldAsync(Guid sessionId, GatePlayer player, CancellationToken stop);

    // 以会话、旧版本、操作和 requestId 去重；提交后返回不同的十进制字符串版本。
    // InvalidArgument / PermissionDenied / FailedPrecondition 表示确定未提交；
    // 结果未知时返回 Unavailable，并允许按原请求查询或重放。
    Task<GateDestination> ChangeSceneAsync(GateSceneCall current, SceneKind target, string requestId, CancellationToken stop, string partyCode = "");
    Task<GateSnapshot> SnapshotAsync(GateSceneCall current, CancellationToken stop);

    // Scene 按版本和序号围栏执行，以权威速度 × Gate 核定的 Elapsed 为位移上限，再应用碰撞等规则。
    Task<GateSnapshot> MoveAsync(GateSceneCall current, GateMove move, CancellationToken stop);

    // 按 SessionId 回收所属 Login、Base 和场景资源，包括上游已完成但 Gate 未收到回执的操作。
    // 后端负责关闭重试或租约回收，并拒绝迟到的旧会话写入。
    Task CloseSessionAsync(Guid sessionId, CancellationToken stop);
}
