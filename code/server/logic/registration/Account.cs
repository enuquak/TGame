using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 每次注册或登录都经 EntityManager 创建并登记独立实体。只有验证成功才发布会话。
public sealed partial class Account : EntityBase
{
    private readonly EntityManager entities;
    private readonly ServerNode node;
    private readonly string directory;

    internal Account(string id, PeerIdentity gate, ServerNode node, string directory, EntityManager entities) : base(id)
    {
        Gate = gate;
        this.node = node;
        this.entities = entities;
        this.directory = directory;
    }

    internal PeerIdentity Gate { get; }
    internal DateTimeOffset Expires { get; private set; }
    public string AccountId => Verified.AccountId;
    private AccountSummary Verified => verified ?? throw new InvalidOperationException("Account is not authenticated.");
    private AccountSummary? verified;

    internal Task<AccountSummary> RegisterAsync(RegisterAccount request, CancellationToken stop) =>
        entities.InvokeHandlerAsync(this, token => node.CallPeerAsync<AccountSummary>(directory, request, token), stop);

    internal Task<AccountSummary> AuthenticateAsync(AuthenticateAccount request, TimeSpan lifetime, CancellationToken stop) =>
        entities.InvokeHandlerAsync(this, async token =>
        {
            var summary = await node.CallPeerAsync<AccountSummary>(directory, request, token);
            token.ThrowIfCancellationRequested();
            verified = summary;
            Expires = DateTimeOffset.UtcNow + lifetime;
            return summary.Clone();
        }, stop);

    internal Task<T> RunVerifiedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken stop) =>
        entities.InvokeHandlerAsync(this, async token =>
        {
            var remaining = Expires - DateTimeOffset.UtcNow;
            if (verified is null || remaining <= TimeSpan.Zero)
            {
                throw AccountDirectory.Error(StatusCode.Unauthenticated, "Invalid account session.");
            }

            // 扫描器只负责回收；已开始的业务在到期时即取消。
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            lifetime.CancelAfter(remaining);
            var result = await work(lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            return result;
        }, stop);
}
