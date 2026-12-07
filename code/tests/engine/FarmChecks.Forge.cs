using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static partial class FarmChecks
{
    internal static async Task ForgeAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var mine = config.DefaultDungeon ?? throw new Exception("缺少暗泉副本。");
        if (!mine.Spawns.Any(s => s.ItemId == "copper_ore" && s.IsResource && s.Kind == SpawnKind.Ore))
        {
            throw new Exception("暗泉尚无可采集的铜矿脉。");
        }

        var recipe = config.Farm!.Furnace!;
        var clock = new Clock();
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var writes = new FailedWrite(store);
        var persistence = new EntityPersistence(logic, services.Ids, writes);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var player = await players.CreateAsync(stop);
        var id = player.Id;
        var read = new FarmCommand { Operation = FarmOperation.Read };
        Task<FarmResult> Send(FarmCommand cmd) => logic.InvokeAsync(() => player.ApplyFarmAsync(
            new ApplyFarmCommand { BaseId = id, Command = cmd }, config, clock, stop), stop);
        var state = await Send(read);
        FarmCommand Make(FarmOperation op) => new()
        {
            Operation = op, RequestId = services.Ids.GenId(), ExpectedRevision = state.Revision
        };

        await Refused(() => Send(Make(FarmOperation.LightFurnace)), StatusCode.FailedPrecondition);
        await logic.InvokeAsync(() => player.SettleAsync(new ApplyResourceSettlement
        {
            BaseId = id, ItemId = recipe.OreItem, Quantity = recipe.OreCost, SettlementId = "copper-vein-fixture"
        }, config, stop), stop);
        var light = Make(FarmOperation.LightFurnace);
        writes.Reject = true;
        await Refused(() => Send(light), StatusCode.Unavailable);
        state = await Send(light);
        if (state.Furnace.Ore != 0 || !state.Furnace.HasReadyAt || state.Furnace.Ready || !state.Equals(await Send(light)))
        {
            throw new Exception("生火重投应只消耗一批矿石。");
        }
        await Refused(() => Send(Make(FarmOperation.CollectBar)), StatusCode.FailedPrecondition);
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.Furnace.ReadyAt);
        state = await Send(read);
        if (!state.Furnace.Ready)
        {
            throw new Exception("重新加载后的熔炉应在服务器日界就绪。");
        }
        var collect = Make(FarmOperation.CollectBar);
        state = await Send(collect);
        if (state.Furnace.HasReadyAt || state.Furnace.Bars != 1 || !state.Equals(await Send(collect)))
        {
            throw new Exception("收锭重投改变了库存。");
        }
    }
}
