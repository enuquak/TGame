using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed class LoginAccounts(ServerNode node, EntityManager entities, EntityStorageOptions storage)
{
    private sealed record Session(Account Account, DateTimeOffset Expires);
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);

    public void Bind()
    {
        node.Methods.Bind<RegisterAccount, AccountSummary>(RegisterAsync);
        node.Methods.Bind<AuthenticateAccount, AuthenticatedAccount>(AuthenticateAsync);
        node.Methods.Bind<AccountSession, Empty>(CloseAsync);
        node.Methods.Bind<CreateCharacter, CharacterLocation>((gate, request, stop) =>
            GetVerified(gate, request.Session).CreateCharacterAsync(request.RequestId, stop));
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

    private async Task<AuthenticatedAccount> AuthenticateAsync(PeerIdentity gate, AuthenticateAccount request, CancellationToken stop)
    {
        var account = await CreateAsync(gate, stop);
        try
        {
            var summary = await account.AuthenticateAsync(request, stop);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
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
        if (handle?.Token.Length != 64 ||
            !sessions.TryGetValue(handle.Token, out var session) ||
            session.Account.Gate != gate ||
            session.Expires <= DateTimeOffset.UtcNow)
        {
            throw AccountDirectory.Error(StatusCode.Unauthenticated, "Invalid account session.");
        }

        return session.Account;
    }

    private async Task<Empty> CloseAsync(PeerIdentity gate, AccountSession handle, CancellationToken stop)
    {
        var account = GetVerified(gate, handle);
        if (sessions.TryRemove(handle.Token, out _))
        {
            await entities.DestroyAsync(account.Id);
        }

        return new Empty();
    }

    public async Task ExpireAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stop))
        {
            foreach (var (token, session) in sessions)
            {
                if (session.Expires <= DateTimeOffset.UtcNow && sessions.TryRemove(token, out _))
                {
                    await entities.DestroyAsync(session.Account.Id);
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
