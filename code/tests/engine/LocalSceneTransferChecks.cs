using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class LocalSceneTransferChecks
{
    internal static async Task RunAsync(TestServices services, LogicThread logic, CancellationToken stop)
    {
        var ids = services.Ids;
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var entities = new EntityManager(logic, ids, routers);
        var points = new SceneSinglePoints(logic, new SceneInstances(logic, ids), entities);
        var schema = BusinessPropertySchema.Create();
        SceneSinglePoint CreatePoint(string id, SceneInstance scene) => new(id, scene, logic, schema);
        var world = await points.OpenAsync(SceneKind.World, CreatePoint, stop);
        var dungeon = await points.OpenAsync(SceneKind.Dungeon, CreatePoint, stop);
        var closed = await points.OpenAsync(SceneKind.Dungeon, CreatePoint, stop);
        var closedEntry = closed.Entry!.Id;
        await points.CloseAsync(closed);

        using var store = new MongoEntityArchiveStore(new EntityStorageOptions().CollectionName, new MemoryArchiveCommands().ExecuteAsync);
        var players = new PlayerService(logic, entities, schema, new EntityPersistence(logic, ids, store), ids);
        var player = await players.CreateAsync(stop);
        var methods = new EntityMethods();
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        PlayerPairProtocol.Bind(methods);
        new SceneAdmissionService(logic, entities, new PlayerSouls(logic, entities, calls, ids)).Bind(methods);
        var config = TestNodes.LoadConfiguration();
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        new PlayerSceneEntry(config, directory, calls).Bind(methods);
        await using var mainLease = await directory.PublishAsync(config.MainScene!, new(world.Id, world.Entry!.Id), stop);
        var start = await calls.CallAsync<SceneAdmission>(world.Entry!.Id, new AdmitPlayer
        {
            BaseId = player.Id, SoulId = player.SoulId, SceneId = world.Id
        }, stop);
        var soul = (PlayerSoul)world.FindMember(start.SoulId)!;
        await soul.Visit.ReportPositionAsync(start.Version, _ => Task.FromResult((7, 11)), stop);
        var request = new TransferPlayer
        {
            BaseId = player.Id, SoulId = soul.Id, Version = start.Version, SceneId = closed.Id,
            RequestId = ids.GenId(), Destination = TransferPlayer.Types.Destination.Dungeon
        };
        await RejectAsync(() => calls.CallAsync<SceneAdmission>(closedEntry, request, stop), StatusCode.Unavailable);
        if (soul.Scene != world || world.FindMember(soul.Id) != soul ||
            (soul.Visit.Version, soul.Visit.X, soul.Visit.Y) != (start.Version, 7, 11))
        {
            throw new Exception("目标已关闭时必须保留来源成员、版本和位置。");
        }

        routers.BeforeRegister = (_, _) => throw new Exception("本机移交重复登记了实体。");
        request.SceneId = dungeon.Id;
        var enter = new EnterDungeon { Version = start.Version, RequestId = request.RequestId };
        Task<SceneAdmission> EnterAsync() => calls.CallAsync<SceneAdmission>(player.Id, enter, stop);
        await RejectAsync(EnterAsync, StatusCode.Unavailable);
        await using var dungeonLease = await directory.PublishAsync(config.DefaultDungeon!, new(dungeon.Id, dungeon.Entry!.Id), stop);
        enter.Dungeon = config.MainScene!.Name;
        await RejectAsync(EnterAsync, StatusCode.InvalidArgument);
        enter.Dungeon = config.DefaultDungeon!.Name;
        enter.Version = ids.GenId();
        await RejectAsync(EnterAsync, StatusCode.FailedPrecondition);
        if (world.FindMember(soul.Id) != soul || soul.Visit.Version != start.Version)
        {
            throw new Exception("Base 拒绝切场后改变了来源归属或版本。");
        }

        enter.Version = start.Version;
        // 调用方丢弃首次应答，只保留提交后的独立位置查询，再按原请求重试。
        await EnterAsync();
        var committedVersion = soul.Visit.Version;
        var entered = await EnterAsync();
        var replay = await calls.CallAsync<SceneAdmission>(dungeon.Entry.Id, request, stop);
        var location = await calls.CallAsync<SoulLocation>(soul.Id, new GetSoulLocation(), stop);
        if (!entered.Equals(replay) ||
            entered.Version != committedVersion ||
            entered.Version == start.Version ||
            location.Version != entered.Version ||
            location.SceneId != dungeon.Id ||
            soul.Scene != dungeon ||
            world.FindMember(soul.Id) is not null ||
            dungeon.FindMember(soul.Id) != soul ||
            entities.Find(soul.Id) != soul ||
            !routers.Contains(router, soul.Id))
        {
            throw new Exception("本机移交没有保持 Soul 对象、路由或原始回执。");
        }

        await points.CloseAsync(dungeon);
        await points.CloseAsync(world);
        await entities.DestroyAsync(player.Id, stop);
    }

    internal static async Task RejectAsync(Func<Task> call, StatusCode code)
    {
        try
        {
            await call();
        }
        catch (RpcException error) when (error.StatusCode == code)
        {
            return;
        }

        throw new Exception($"切场请求应返回 {code}。");
    }
}
