using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Business.Properties;
using TGame.Transport;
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
        var persistence = new EntityPersistence(logic, services.Ids, new RejectFirstQuestWrite(store));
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
        // 第一次入包已确认，随后任务归档失败。上游须用原结算重投。
        try
        {
            await calls.CallAsync<SettlementReceipt>(id, grant, stop);
            throw new Exception("任务归档失败时结算已应答成功。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
        {
        }

        var deliveries = await Task.WhenAll(calls.CallAsync<SettlementReceipt>(id, grant, stop),
            calls.CallAsync<SettlementReceipt>(id, grant, stop));
        if (!deliveries[0].Equals(deliveries[1]) || deliveries[0].BalanceAfter != grant.Quantity)
        {
            throw new Exception("任务归档重试改变了已确认的库存。");
        }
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

        await entities.DestroyAsync(id, stop);
        await players.LoadAsync(id, stop);
        var replay = await calls.CallAsync<QuestEventResult>(id, talk, stop);
        var replayGather = await calls.CallAsync<QuestEventResult>(id, gather, stop);
        if (!replay.Equals(talked) || !replayGather.Equals(gathered))
        {
            throw new Exception("读档后重投改变了原事件的命中结果。");
        }

        talk.NpcId = unrelated.NpcId;
        try
        {
            await calls.CallAsync<QuestEventResult>(id, talk, stop);
            throw new Exception("同一事件 ID 改变目标后仍通过。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
        {
        }

        talk.BaseId = services.Ids.GenId();
        try
        {
            await calls.CallAsync<QuestEventResult>(id, talk, stop);
            throw new Exception("投给其他角色的交谈事件通过。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.PermissionDenied)
        {
        }
    }

    private sealed class RejectFirstQuestWrite(IEntityArchiveStore inner) : IEntityArchiveStore
    {
        private bool rejected;

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) => inner.ReadAsync(request, stop);

        public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            if (!rejected && request.Fields.ContainsKey(PlayerAttributes.QuestEventsFieldNumber))
            {
                rejected = true;
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟任务归档失败"));
            }

            return inner.WriteAsync(request, stop);
        }
    }
}
