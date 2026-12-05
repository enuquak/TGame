using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal sealed partial class MemoryAccountStore : IAccountStore
{
    internal readonly ConcurrentDictionary<string, StoredAccount> Accounts = new();
    internal bool FailWrite;
    internal bool LoseReply;

    public Task<StoredAccount?> FindAsync(string name, CancellationToken stop) =>
        Task.FromResult(Accounts.GetValueOrDefault(name));

    public Task<StoredAccount> InsertOrReadAsync(string name, StoredAccount candidate, CancellationToken stop)
    {
        if (FailWrite)
        {
            FailWrite = false;
            throw new IOException("Account write failed.");
        }

        var saved = Accounts.GetOrAdd(name, candidate);
        if (LoseReply)
        {
            LoseReply = false;
            throw new IOException("Account write reply lost.");
        }

        return Task.FromResult(saved);
    }
}

internal static class AccountRegistrationChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var gate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 1), config);
        var login = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), config);
        var db = services.CreateNode(new ServerProcess(ProcessType.DBMgrSvr, 1), config);
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var store = new MemoryAccountStore();
        RegistrationServices.BindDirectory(db, new AccountDirectory(store, services.Ids));
        var sessions = new LoginAccounts(login, entities, config.EntityStorage!);
        sessions.Bind();
        await using var gl = new MemoryPeerConnection(gate, 1, login, 2, services.Ids.GenId(), stop);
        await using var ld = new MemoryPeerConnection(login, 2, db, 3, services.Ids.GenId(), stop);

        var credentials = new AccountCredentials { LoginName = " Ｔest ", Password = "example-secret" };
        var register = new RegisterAccount { Credentials = credentials, RequestId = "first" };
        Task<AccountSummary> Register(RegisterAccount request) => gate.CallPeerAsync<AccountSummary>(login.Name, request, stop);

        store.FailWrite = true;
        await MongoArchiveChecks.ExpectErrorAsync(() => Register(register), StatusCode.Unavailable);
        store.LoseReply = true;
        await MongoArchiveChecks.ExpectErrorAsync(() => Register(register), StatusCode.Unavailable);
        credentials.LoginName = "test";
        var replies = await Task.WhenAll(Register(register), Register(register));
        var id = replies[0].AccountId;
        if (replies[1].AccountId != id || store.Accounts.Count != 1 || store.Accounts["TEST"].Id != id)
        {
            throw new Exception("重放应返回规范名称对应的唯一持久账号。");
        }

        var rival = register.Clone();
        rival.RequestId = "second";
        await MongoArchiveChecks.ExpectErrorAsync(() => Register(rival), StatusCode.AlreadyExists);
        rival.RequestId = register.RequestId;
        rival.Credentials.Password = "different";
        await MongoArchiveChecks.ExpectErrorAsync(() => Register(rival), StatusCode.AlreadyExists);
        var auth = new AuthenticateAccount { Credentials = rival.Credentials };
        await MongoArchiveChecks.ExpectErrorAsync(() => gate.CallPeerAsync<AuthenticatedAccount>(login.Name, auth, stop),
            StatusCode.Unauthenticated);
        auth.Credentials = credentials;
        var result = await gate.CallPeerAsync<AuthenticatedAccount>(login.Name, auth, stop);
        var peer = new PeerIdentity(gate.Name, 1);
        if (sessions.GetVerified(peer, result.Session).AccountId != id || result.Account.PlayerIds.Count != 0)
        {
            throw new Exception("首次验证应得到已登记、尚无角色的 Account。");
        }

        await MongoArchiveChecks.ExpectErrorAsync(() => db.CallPeerAsync<AccountSummary>(login.Name, register, stop),
            StatusCode.PermissionDenied);
        var otherGate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 2), config);
        await using var otherLink = new MemoryPeerConnection(otherGate, 4, login, 2, services.Ids.GenId(), stop);
        Task<Empty> CloseAsync(ServerNode caller) => caller.CallPeerAsync<Empty>(login.Name, result.Session, stop);
        await MongoArchiveChecks.ExpectErrorAsync(() => CloseAsync(otherGate), StatusCode.Unauthenticated);
        await Task.WhenAll(CloseAsync(gate), CloseAsync(gate));
        await CloseAsync(gate);
        await MongoArchiveChecks.ExpectErrorAsync(() => CloseAsync(otherGate), StatusCode.Unauthenticated);
        await MongoArchiveChecks.ExpectErrorAsync(() => CloseAsync(db), StatusCode.PermissionDenied);
        await MongoArchiveChecks.ExpectErrorAsync(() => Task.FromResult(sessions.GetVerified(peer, result.Session)),
            StatusCode.Unauthenticated);

        // 两个不同请求从空目录竞争同一名称。
        register.Credentials.LoginName = "race";
        rival.Credentials.LoginName = " RACE ";
        rival.RequestId = "rival";
        async Task<bool> WonAsync(RegisterAccount request)
        {
            try
            {
                await Register(request);
                return true;
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.AlreadyExists)
            {
                return false;
            }
        }

        var winners = await Task.WhenAll(WonAsync(register), WonAsync(rival));
        if (winners.Count(won => won) != 1 || store.Accounts.Count != 2)
        {
            throw new Exception("同名并发注册必须只有一个赢家。");
        }
    }
}
