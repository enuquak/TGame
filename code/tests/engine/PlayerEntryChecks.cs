using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class PlayerEntryChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var configuration = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(configuration);
        logic.Start();
        await logic.InvokeAsync(() => CheckAsync(services, configuration, logic, deadline.Token), deadline.Token);
    }

    private static async Task CheckAsync(TestServices services, ServerConfiguration configuration,
        LogicThread logic, CancellationToken stop)
    {
        var main = configuration.MainScene ?? throw new Exception("入场检查需要配置主场景。");
        var first = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var second = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 2).Name, 2);
        var routers = new MemoryEntityRouters(new RouterMember(first, true), new RouterMember(second, true));
        var entities = new EntityManager(logic, services.Ids, routers);
        var scenes = new SceneInstances(logic, services.Ids);
        var points = new SceneSinglePoints(logic, scenes, entities);
        var schema = BusinessPropertySchema.Create();
        SceneSinglePoint CreatePoint(string id, SceneInstance scene) => new(id, scene, logic, schema);
        var dungeon = await points.OpenAsync(SceneKind.Dungeon, CreatePoint, stop);
        var world = await points.OpenAsync(main.Kind, CreatePoint, stop);
        var entryId = world.Entry!.Id;

        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, schema, persistence, services.Ids);
        var player = await players.CreateAsync(stop);
        var soulId = player.SoulId;

        var methods = new EntityMethods();
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var souls = new PlayerSouls(logic, entities, calls, services.Ids);
        var directory = new MainDirectory(main, new SceneLocation(world.Id, entryId));
        PlayerPairProtocol.Bind(methods);
        new PlayerSceneEntry(configuration, directory, calls).Bind(methods);
        new SceneAdmissionService(logic, entities, souls).Bind(methods);
        Task<SceneAdmission> EnterAsync() => calls.CallAsync<SceneAdmission>(player.Id, new EnterMainWorld(), stop);

        // 第二个 Router 拒绝登记时，第一个已有记录，失败路径必须补偿。
        var injected = false;
        routers.BeforeRegister = (peer, _) =>
        {
            if (peer == second && routers.Contains(first, soulId))
            {
                injected = true;
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟 Soul 登记失败。"));
            }

            return Task.CompletedTask;
        };

        try
        {
            await EnterAsync();
            throw new Exception("Soul 登记失败时入场仍返回成功。");
        }
        catch (RpcException error) when (injected && error.StatusCode == StatusCode.Unavailable)
        {
        }
        finally
        {
            routers.BeforeRegister = null;
        }

        CheckSoulAbsent();

        var admission = await EnterAsync();
        var location = await calls.CallAsync<SoulLocation>(soulId, new GetSoulLocation(), stop);
        if (!IdText.IsValid(admission.Version) || location.Version != admission.Version || location.SceneId != world.Id)
        {
            throw new Exception("入场回执与 Soul 当前进场版本不一致。");
        }
        // 场景入口只确认实例，Base 在核对目录后为玩家补上场景名。
        var expectedDirect = new SceneAdmission
        {
            BaseId = player.Id, SoulId = soulId, SceneId = world.Id, EntryId = entryId, Version = admission.Version
        };
        var expected = expectedDirect.Clone();
        expected.SceneName = main.Name;
        var soul = entities.Find(soulId) as PlayerSoul ?? throw new Exception("入场成功后找不到 PlayerSoul。");
        if (soul.BaseAttack != configuration.Levels[1].BaseAttack ||
            !expected.Equals(admission) ||
            world.FindMember(soulId) != soul ||
            soul.Scene != world ||
            dungeon.FindMember(soulId) is not null ||
            !routers.Contains(first, soulId) ||
            !routers.Contains(second, soulId))
        {
            throw new Exception("重试入场的回执、场景归属或 Soul 登记错误。");
        }

        routers.BeforeRegister = (_, _) => throw new Exception("重复入场触发了新的实体登记。");
        var repeated = await EnterAsync();
        var request = new AdmitPlayer { Combat = player.CombatStats(configuration), BaseId = player.Id, SoulId = soulId, SceneId = world.Id };
        var direct = await calls.CallAsync<SceneAdmission>(entryId, request, stop);
        if (!expected.Equals(repeated) ||
            !expectedDirect.Equals(direct) ||
            entities.Find(soulId) != soul ||
            world.FindMember(soulId) != soul ||
            dungeon.FindMember(soulId) is not null)
        {
            throw new Exception("重复入场未复用原有的 Soul 和主场景成员。");
        }

        await entities.DestroyAsync(soulId, stop);
        CheckSoulAbsent();
        if (soul.Scene is not null)
        {
            throw new Exception("Soul 下线后仍持有主场景。");
        }

        routers.BeforeRegister = null;
        await EnterAsync();
        await points.CloseAsync(world);
        CheckSoulAbsent();
        if (entities.Find(player.Id) != player)
        {
            throw new Exception("关闭主场景意外销毁了 Base 上的角色。");
        }

        await entities.DestroyAsync(player.Id, stop);
        await points.CloseAsync(dungeon);

        void CheckSoulAbsent()
        {
            if (entities.Find(soulId) is not null ||
                world.FindMember(soulId) is not null ||
                dungeon.FindMember(soulId) is not null ||
                routers.Contains(first, soulId) ||
                routers.Contains(second, soulId))
            {
                throw new Exception("Soul 在实体表、场景成员或 Router 中有残留。");
            }
        }
    }

    private sealed class MainDirectory(SceneDefinition main, SceneLocation location) : ISceneDirectory
    {
        public Task<SceneLocation?> ResolveAsync(SceneDefinition definition, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            return Task.FromResult<SceneLocation?>(definition == main ? location : null);
        }

        public Task<IAsyncDisposable> PublishAsync(SceneDefinition definition, SceneLocation location, CancellationToken stop) =>
            throw new NotSupportedException();
    }
}
