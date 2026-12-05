using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed class LoginAccounts(ServerNode node, EntityManager entities, EntityStorageOptions storage)
{
    private sealed record Session(Account Account, DateTimeOffset Expires)
    {
        internal volatile bool Closing;
    }
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);
    private const int SessionLockCount = 64;
    private readonly SemaphoreSlim[] sessionLocks = Enumerable.Range(0, SessionLockCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public void Bind()
    {
        node.Methods.Bind<RegisterAccount, AccountSummary>(RegisterAsync);
        node.Methods.Bind<AuthenticateAccount, AuthenticatedAccount>((gate, request, stop) =>
            WithSessionAsync(gate, request.GateSessionId, token => AuthenticateAsync(gate, request, token, stop), stop),
            queueOnReceive: true);
        node.Methods.Bind<AccountSession, Empty>((gate, handle, stop) =>
            WithSessionAsync(gate, handle.GateSessionId, token =>
                CloseAsync(gate, token ?? handle.Token, stop), stop), queueOnReceive: true);
        node.Methods.Bind<CreateCharacter, CharacterLocation>((gate, request, stop) =>
            GetVerified(gate, request.Session).CreateCharacterAsync(request.RequestId, request.Name, stop));
        node.Methods.Bind<SelectCharacter, CharacterLocation>((gate, request, stop) =>
            GetVerified(gate, request.Session).SelectCharacterAsync(request.PlayerId, stop));
    }

    private Task<Account> CreateAsync(PeerIdentity gate, CancellationToken stop)
    {
        RequirePeer(gate, ProcessType.GateSvr);
        return entities.CreateAsync(id => new Account(id, gate, node, storage.Members[0]), stop);
    }

    private async Task<AccountSummary> RegisterAsync(PeerIdentity gate, RegisterAccount request, CancellationToken stop)
    {
        var account = await CreateAsync(gate, stop);
        try
        {
            return await account.RegisterAsync(request, stop);
        }
        finally
        {
            await entities.DestroyAsync(account.Id);
        }
    }

    private async Task<T> WithSessionAsync<T>(PeerIdentity gate, string sessionId, Func<string?, Task<T>> action,
        CancellationToken stop)
    {
        RequirePeer(gate, ProcessType.GateSvr);
        if (sessionId.Length == 0)
        {
            return await action(null);
        }

        if (!Guid.TryParseExact(sessionId, "N", out var id))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid Gate session.");
        }

        var token = PlayerControlIdentity.GatePrefix(gate) + Convert.ToHexString(SHA256.HashData(id.ToByteArray()));
        var mutex = sessionLocks[(uint)id.GetHashCode() % SessionLockCount];
        await mutex.WaitAsync(stop);
        try
        {
            return await action(token);
        }
        finally
        {
            mutex.Release();
        }
    }

    private async Task<AuthenticatedAccount> AuthenticateAsync(PeerIdentity gate, AuthenticateAccount request,
        string? scopedToken, CancellationToken stop)
    {
        var account = await CreateAsync(gate, stop);
        try
        {
            var summary = await account.AuthenticateAsync(request, stop);
            var token = scopedToken ?? PlayerControlIdentity.GatePrefix(gate) + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (scopedToken != null && sessions.ContainsKey(token))
            {
                var existing = GetVerified(gate, new AccountSession { Token = token });
                if (existing.AccountId != summary.AccountId)
                {
                    throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Session already authenticated.");
                }

                await entities.DestroyAsync(account.Id);
                return new AuthenticatedAccount { Account = summary, Session = new AccountSession { Token = token } };
            }

            if (!sessions.TryAdd(token, new Session(account, DateTimeOffset.UtcNow + SessionLifetime)))
            {
                throw new InvalidOperationException("Account session collision.");
            }

            return new AuthenticatedAccount { Account = summary, Session = new AccountSession { Token = token } };
        }
        catch
        {
            await entities.DestroyAsync(account.Id);
            throw;
        }
    }

    internal Account GetVerified(PeerIdentity gate, AccountSession? handle)
    {
        RequirePeer(gate, ProcessType.GateSvr);
        if (handle is null ||
            !sessions.TryGetValue(handle.Token, out var session) ||
            session.Closing ||
            session.Account.Gate != gate ||
            session.Expires <= DateTimeOffset.UtcNow)
        {
            throw AccountDirectory.Error(StatusCode.Unauthenticated, "Invalid account session.");
        }

        return session.Account;
    }

    private async Task<Empty> CloseAsync(PeerIdentity gate, string token, CancellationToken stop)
    {
        RequirePeer(gate, ProcessType.GateSvr);
        if (sessions.TryGetValue(token, out var session))
        {
            if (session.Account.Gate != gate)
            {
                throw AccountDirectory.Error(StatusCode.Unauthenticated, "Invalid account session.");
            }

            await CloseSessionAsync(token, session);
            return new Empty();
        }

        // 关闭后不保存墓碑。即使 Login 重启，原 Gate 也能重放；旧版随机句柄随进程重启失效。
        var prefix = PlayerControlIdentity.GatePrefix(gate);
        var suffix = token.AsSpan();
        if (token.StartsWith(prefix, StringComparison.Ordinal))
        {
            suffix = suffix[prefix.Length..];
        }

        if (suffix.Length != 64 || suffix.ContainsAnyExcept("0123456789ABCDEF"))
        {
            throw AccountDirectory.Error(StatusCode.Unauthenticated, "Invalid account session.");
        }

        return new Empty();
    }

    private async Task CloseSessionAsync(string token, Session session)
    {
        session.Closing = true;
        // EntityManager 合并同一实体的在途销毁；确认完成后才允许无状态重放。
        await entities.DestroyAsync(session.Account.Id);
        sessions.TryRemove(new KeyValuePair<string, Session>(token, session));
    }

    public async Task ExpireAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stop))
        {
            foreach (var (token, session) in sessions)
            {
                if (session.Expires <= DateTimeOffset.UtcNow)
                {
                    await CloseSessionAsync(token, session);
                }
            }
        }
    }

    internal static void RequirePeer(PeerIdentity peer, ProcessType role)
    {
        if (!ServerProcess.TryParse(peer.Name, out var process) || process.Type != role)
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "Unexpected registration peer.");
        }
    }
}
