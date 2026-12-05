using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class QuestChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var methods = new EntityMethods();
        InventoryProtocol.Bind(methods, config);
        QuestProtocol.Bind(methods, config);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var player = await players.CreateAsync(stop);
        var id = player.Id;

        var gather = new ConfirmedGather { BaseId = id, SettlementId = services.Ids.GenId() };
        try
        {
            await calls.CallAsync<QuestEventResult>(id, gather, stop);
            throw new Exception("无入包记录的采集事件通过。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition)
        {
        }

        var grant = new ApplyResourceSettlement { BaseId = id, SettlementId = gather.SettlementId, ItemId = "wood", Quantity = 3 };
        await calls.CallAsync<SettlementReceipt>(id, grant, stop);
        var gathered = await calls.CallAsync<QuestEventResult>(id, gather, stop);
        var talk = new ConfirmedNpcTalk { BaseId = id, EventId = services.Ids.GenId(), NpcId = "guide" };
        var talked = await calls.CallAsync<QuestEventResult>(id, talk, stop);
        var unrelated = talk.Clone();
        unrelated.EventId = services.Ids.GenId();
        unrelated.NpcId = "other";
        var missed = await calls.CallAsync<QuestEventResult>(id, unrelated, stop);
        if (gathered.EventId != gather.SettlementId ||
            gathered.MatchedSteps.Single().Key != "gather_wood" ||
            talked.EventId != talk.EventId ||
            talked.MatchedSteps.Single().Key != "meet_guide" ||
            missed.MatchedSteps.Count != 0)
        {
            throw new Exception("权威事件来源、目标或步骤匹配错误。");
        }
    }
}
