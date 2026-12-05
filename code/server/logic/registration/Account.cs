using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 每次注册或登录都经 EntityManager 创建并登记独立实体。只有验证成功才发布会话。
public sealed partial class Account : EntityBase
{
    private readonly ServerNode node;
    private readonly string directory;

    internal Account(string id, PeerIdentity gate, ServerNode node, string directory) : base(id)
    {
        Gate = gate;
        this.node = node;
        this.directory = directory;
    }

    internal PeerIdentity Gate { get; }
    public string AccountId => Verified.AccountId;
    private AccountSummary Verified => verified ?? throw new InvalidOperationException("Account is not authenticated.");
    private AccountSummary? verified;

    internal Task<AccountSummary> RegisterAsync(RegisterAccount request, CancellationToken stop) =>
        node.CallPeerAsync<AccountSummary>(directory, request, stop);

    internal async Task<AccountSummary> AuthenticateAsync(AuthenticateAccount request, CancellationToken stop)
    {
        verified = await node.CallPeerAsync<AccountSummary>(directory, request, stop);
        return verified.Clone();
    }
}
