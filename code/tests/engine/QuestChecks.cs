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
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, new RejectFirstQuestWrite(store));
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var methods = new EntityMethods();
        InventoryProtocol.Bind(methods, config);
        QuestProtocol.Bind(methods, config);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var player = await players.CreateAsync(stop);
        var id = player.Id;

        var query = new GetQuests { OwnerBaseId = id };
        Task<QuestSnapshot> Read() => calls.CallAsync<QuestSnapshot>(id, query, stop);
        var initial = await Read();
        var initialGuide = initial.Quests.Single(quest => quest.TargetId == "guide");
        var initialWood = initial.Quests.Single(quest => quest.TargetId == "wood");
        var npc = config.MainScene!.Spawns.Single(spawn => spawn.Kind == SpawnKind.Npc && spawn.Key == initialGuide.TargetId);
        if (initialGuide.TargetName != npc.Name || initialWood.TargetName != config.Items[initialWood.TargetId])
        {
            throw new Exception("任务目标名称应与场景 NPC 或物品目录一致。");
        }

        if (initial.BaseId != id || initial.Quests.Any(quest => quest.Count != 0 || quest.Completed))
        {
            throw new Exception("初始任务快照错误。");
        }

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
        var earlyFish = grant.Clone();
        earlyFish.ItemId = "fish";
        earlyFish.SettlementId = services.Ids.GenId();
        await calls.CallAsync<SettlementReceipt>(id, earlyFish, stop);
        var earlyGather = new ConfirmedGather { BaseId = id, SettlementId = earlyFish.SettlementId };
        var beforeTalk = await calls.CallAsync<QuestEventResult>(id, earlyGather, stop);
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

        var afterTalk = await calls.CallAsync<QuestEventResult>(id, earlyGather, stop);
        if (beforeTalk.MatchedSteps.Count != 0 || !afterTalk.Equals(beforeTalk))
        {
            throw new Exception("旧采集事件重投后推进了当时尚未开始的步骤。");
        }

        var partial = await Read();
        var wood = partial.Quests.Single(quest => quest.QuestId == "gather_wood");
        var guide = partial.Quests.Single(quest => quest.QuestId == "meet_guide");
        if (wood.Count != 1 ||
            wood.Required != 2 ||
            wood.Completed ||
            guide.StepNumber != 2 ||
            guide.Count != 0 ||
            guide.Completed)
        {
            throw new Exception("读档后应保留部分采集进度，交谈应进入第二步。");
        }

        grant.SettlementId = services.Ids.GenId();
        await calls.CallAsync<SettlementReceipt>(id, grant, stop);
        grant.ItemId = guide.TargetId;
        grant.SettlementId = services.Ids.GenId();
        await calls.CallAsync<SettlementReceipt>(id, grant, stop);
        var challenge = services.Ids.GenId();
        var clear = new ConfirmedDungeonCleared { BaseId = id, DungeonKey = "FirstDungeon", EventId = challenge, SceneId = challenge };
        var clearReceipt = await calls.CallAsync<QuestEventResult>(id, clear, stop);
        if (clearReceipt.MatchedSteps.Single().Key != "clear_first_dungeon")
        {
            throw new Exception("通关事件没有推进配置的副本任务。");
        }
        var completed = await Read();
        if (completed.Quests.Any(quest => !quest.Completed || quest.Count != quest.Required))
        {
            throw new Exception("达到最后一步所需次数后应完成任务。");
        }

        await entities.DestroyAsync(id, stop);
        await players.LoadAsync(id, stop);
        var repeatedClear = await calls.CallAsync<QuestEventResult>(id, clear, stop);
        if (!clearReceipt.Equals(repeatedClear))
        {
            throw new Exception("重登后同一挑战未返回原回执。");
        }
        var afterLoad = await Read();
        grant.SettlementId = services.Ids.GenId();
        await calls.CallAsync<SettlementReceipt>(id, grant, stop);
        var afterExtra = await Read();
        if (!afterLoad.Quests.Equals(completed.Quests) || !afterExtra.Quests.Equals(completed.Quests))
        {
            throw new Exception("角色恢复或后续事件改变了已完成任务。");
        }

        var other = await players.CreateAsync(stop);
        try
        {
            await calls.CallAsync<QuestSnapshot>(other.Id, query, stop);
            throw new Exception("错误归属的角色取得了任务快照。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.PermissionDenied)
        {
        }

        var otherSnapshot = await calls.CallAsync<QuestSnapshot>(other.Id, new GetQuests { OwnerBaseId = other.Id }, stop);
        if (!otherSnapshot.Quests.Equals(initial.Quests))
        {
            throw new Exception("其他角色继承了任务进度。");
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
