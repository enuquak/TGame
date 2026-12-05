using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 主连接建立时登记实体，账号身份仅在 DBMgr 验证成功后生效。
public sealed partial class Account : EntityBase
{
    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);
    private sealed record Authentication(string AccountId, DateTimeOffset Expires);

    private readonly DateTimeOffset pendingExpires = DateTimeOffset.UtcNow + SessionLifetime;
    private volatile Authentication? verified;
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
    internal bool IsAuthenticated => verified is not null;
    internal DateTimeOffset Expires => verified?.Expires ?? pendingExpires;
    public string AccountId => verified?.AccountId ?? throw new InvalidOperationException("Account is not authenticated.");

    internal Task<AccountSummary> RegisterAsync(RegisterAccount request, CancellationToken stop) =>
        RunAsync(token => node.CallPeerAsync<AccountSummary>(directory, request, token), false, stop);

    internal Task<AccountSummary> AuthenticateAsync(AuthenticateAccount request, TimeSpan lifetime, CancellationToken stop) =>
        RunAsync(async token =>
        {
            var summary = await node.CallPeerAsync<AccountSummary>(directory, request, token);
            token.ThrowIfCancellationRequested();
            if (Expires <= DateTimeOffset.UtcNow)
            {
                throw AccountDirectory.Error(StatusCode.Unauthenticated, "Account session expired.");
            }

            if (verified is { } previous && previous.AccountId != summary.AccountId)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Session already authenticated.");
            }

            verified ??= new Authentication(summary.AccountId, DateTimeOffset.UtcNow + lifetime);
            return summary;
        }, false, stop);

    internal Task<T> RunVerifiedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken stop) =>
        RunAsync(work, true, stop);

    private Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, bool requireVerified, CancellationToken stop) =>
        entities.InvokeHandlerAsync(this, async token =>
        {
            var remaining = Expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || (requireVerified && !IsAuthenticated))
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
