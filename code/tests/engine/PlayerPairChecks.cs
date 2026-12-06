using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class PlayerPairChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();

        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var entities = new EntityManager(logic, services.Ids, routers);
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var methods = new EntityMethods();
        PlayerPairProtocol.Bind(methods);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var souls = new PlayerSouls(logic, entities, calls, services.Ids);

        var player = await players.CreateAsync(token);
        var other = await players.CreateAsync(token);
        var soulId = await logic.InvokeAsync(() => Task.FromResult(player.SoulId), token);
        var otherSoulId = await logic.InvokeAsync(() => Task.FromResult(other.SoulId), token);

        // 阻住首次 Soul 登记，让第二次绑定进入相同的创建窗口。
        var registering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrations = 0;
        routers.BeforeRegister = (_, ct) =>
        {
            Interlocked.Increment(ref registrations);
            registering.TrySetResult();
            return release.Task.WaitAsync(ct);
        };

        var first = souls.BindAsync(player.Id, soulId, token);
        try
        {
            await Task.WhenAny(first, registering.Task).WaitAsync(token);
            if (first.IsCompleted)
            {
                await first;
                throw new Exception("首次绑定在 Soul 登记确认前返回。");
            }

            var concurrent = souls.BindAsync(player.Id, soulId, token);
            await logic.InvokeAsync(() => Task.CompletedTask, token);
            release.TrySetResult();
            await Task.WhenAll(first, concurrent).WaitAsync(token);
            await souls.BindAsync(player.Id, soulId, token);
            if (registrations != 1)
            {
                throw new Exception($"并发及重复绑定应复用同一个 Soul，实际登记 {registrations} 次。");
            }
        }
        finally
        {
            release.TrySetResult();
            routers.BeforeRegister = null;
        }

        await CheckPairAsync(player.Id, player.Id, soulId);
        await CheckPairAsync(soulId, player.Id, soulId);
        try
        {
            await souls.BindAsync(other.Id, soulId, token);
            throw new Exception("同一个 Soul 被绑定给了第二个 Player。");
        }
        catch (InvalidOperationException)
        {
        }
        catch (RpcException error) when (error.StatusCode is StatusCode.AlreadyExists or StatusCode.FailedPrecondition)
        {
        }

        await CheckPairAsync(player.Id, player.Id, soulId);
        await CheckPairAsync(soulId, player.Id, soulId);
        await CheckPairAsync(other.Id, other.Id, otherSoulId);

        await entities.DestroyAsync(soulId, token);
        var remaining = await logic.InvokeAsync(() => Task.FromResult(entities.Find(soulId)), token);
        if (remaining != null || routers.Contains(router, soulId))
        {
            throw new Exception("Soul 销毁后仍有本地实体或 Router 登记。");
        }

        await CheckPairAsync(player.Id, player.Id, soulId);

        async Task CheckPairAsync(string target, string expectedBase, string expectedSoul)
        {
            var pair = await calls.CallAsync<PlayerPair>(target, new GetPlayerPair(), token);
            if (pair.BaseId != expectedBase || pair.SoulId != expectedSoul)
            {
                throw new Exception($"实体 {target} 返回 ({pair.BaseId}, {pair.SoulId})，预期 ({expectedBase}, {expectedSoul})。");
            }
        }
    }
}
