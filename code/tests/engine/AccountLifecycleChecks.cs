using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class AccountLifecycleChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var gate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 1), config);
        var login = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), config);
        var db = services.CreateNode(new ServerProcess(ProcessType.DBMgrSvr, 1), config);
        var host = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var sessions = new LoginAccounts(login, entities, config.EntityStorage!);
        sessions.Bind();

        var reservation = Signal();
        var reserveCancelled = Signal();
        var opened = 0;
        db.Methods.Bind<AuthenticateAccount, AccountSummary>((peer, request, token) =>
            Task.FromResult(new AccountSummary { AccountId = "123" }));
        db.Methods.Bind<ReserveCharacter, CharacterLocation>(async (peer, request, token) =>
        {
            using var cancel = token.Register(() => reserveCancelled.TrySetResult());
            reservation.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Exception("预留应被取消。");
        });
        host.Methods.Bind<OpenAssignedPlayer, CharacterLocation>((peer, request, token) =>
        {
            Interlocked.Increment(ref opened);
            throw new Exception("已取消的创建不应投递到 Base。");
        });
        await using var gl = new MemoryPeerConnection(gate, 1, login, 2, services.Ids.GenId(), stop);
        await using var ld = new MemoryPeerConnection(login, 2, db, 3, services.Ids.GenId(), stop);
        await using var lb = new MemoryPeerConnection(login, 2, host, 4, services.Ids.GenId(), stop);

        var auth = new AuthenticateAccount();
        var signedIn = await gate.CallPeerAsync<AuthenticatedAccount>(login.Name, auth, stop);
        var peer = new PeerIdentity(gate.Name, 1);
        var account = sessions.GetVerified(peer, signedIn.Session);
        var creating = gate.CallPeerAsync<CharacterLocation>(login.Name, new CreateCharacter
        {
            Session = signedIn.Session, RequestId = "in-flight", Name = "落月"
        }, stop);
        await reservation.Task.WaitAsync(stop);

        var admitted = Signal();
        var cancelled = Signal();
        var release = Signal();
        var handler = account.RunVerifiedAsync(async token =>
        {
            logic.VerifyAccess();
            using var cancel = token.Register(() => cancelled.TrySetResult());
            admitted.SetResult();
            // 模拟业务已收到取消，但仍需在逻辑线程完成补偿。
            await release.Task.WaitAsync(stop);
            logic.VerifyAccess();
            return true;
        }, stop);
        await admitted.Task.WaitAsync(stop);
        var closing = gate.CallPeerAsync<Empty>(login.Name, signedIn.Session, stop);
        try
        {
            await Task.WhenAll(cancelled.Task, reserveCancelled.Task).WaitAsync(stop);
            if (closing.IsCompleted)
            {
                throw new Exception("Account 处理尚未排空就返回了关闭确认。");
            }
        }
        finally
        {
            release.TrySetResult();
        }

        await ExpectCancelledAsync(handler);
        await closing;
        await MongoArchiveChecks.ExpectErrorAsync(() => creating, StatusCode.Cancelled);
        await MongoArchiveChecks.ExpectErrorAsync(() => account.SelectCharacterAsync("123", stop), StatusCode.Unavailable);
        if (opened != 0)
        {
            throw new Exception("Account 关闭后仍发出了 Player 创建。");
        }

        // 使用同一认证和处理入口，缩短本次会话的期限，不启动分钟级扫描。
        var expiring = await entities.CreateAsync(id => new Account(id, peer, login, db.Name, entities), stop);
        await expiring.AuthenticateAsync(auth, TimeSpan.FromMilliseconds(500), stop);
        var expiringWork = expiring.RunVerifiedAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        }, stop);
        await ExpectCancelledAsync(expiringWork);
        stop.ThrowIfCancellationRequested();
        await MongoArchiveChecks.ExpectErrorAsync(() => expiring.SelectCharacterAsync("123", stop), StatusCode.Unauthenticated);
        await entities.DestroyAsync(expiring.Id, stop);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task ExpectCancelledAsync(Task task)
    {
        try
        {
            await task;
            throw new Exception("Account 处理应以取消结束。");
        }
        catch (OperationCanceledException)
        {
        }
    }
}
