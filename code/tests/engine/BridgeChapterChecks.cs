using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Business.Properties;
using TGame.Transport;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class BridgeChapterChecks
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
        var writes = new HandInStore(store);
        var persistence = new EntityPersistence(logic, services.Ids, writes);
        var schema = BusinessPropertySchema.Create();
        var players = new PlayerService(logic, entities, schema, persistence, services.Ids);
        var methods = new EntityMethods();
        QuestProtocol.Bind(methods, config);
        InventoryProtocol.Bind(methods, config);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var player = await players.CreateAsync(stop);
        var id = player.Id;
        ConfirmedNpcTalk Talk(string scene = "MainWorld") => new()
        {
            EventId = services.Ids.GenId(), BaseId = id, NpcId = "guide", SceneKey = scene
        };
        Task<QuestEventResult> Say(ConfirmedNpcTalk talk) => calls.CallAsync<QuestEventResult>(id, talk, stop);
        Task<SettlementReceipt> Fish() => calls.CallAsync<SettlementReceipt>(id, new ApplyResourceSettlement
        {
            BaseId = id, SettlementId = services.Ids.GenId(), ItemId = "fish", Quantity = 1
        }, stop);
        async Task Expect(string target, string scene = "MainWorld", string? owner = null)
        {
            var key = owner ?? id;
            var snapshot = await calls.CallAsync<QuestSnapshot>(key, new GetQuests { OwnerBaseId = key, SceneKey = scene }, stop);
            var chapter = snapshot.Chapter;
            if (chapter?.Target != target || chapter.LampLit != (target == "none") ||
                chapter.World != "MainWorld" || chapter.GuideSpawn != "guide" || chapter.FishSpawn != "shoal" ||
                chapter.Objective.Length == 0 || snapshot.Quests.Count != config.Quests.Count)
            {
                throw new Exception($"Expected {target} with chapter references, got {chapter}.");
            }
        }

        await Expect("guide");
        await Say(Talk("FirstDungeon"));
        await Expect("guide");
        await Say(Talk());
        var gatherHint = await Say(Talk());
        if (!gatherHint.ChapterDialogue.Contains("河湾的浅滩"))
        {
            throw new Exception("采鱼阶段再次交谈应提示鱼群位置。");
        }
        await Expect("fish");
        await Fish();
        await Expect("guide");
        await logic.InvokeAsync(() => player.ApplyMarketAsync(new MarketAsset
        {
            Owner = id, Item = "fish", Delta = -1, Receipt = services.Ids.GenId()
        }, stop), stop);
        await Expect("fish");
        var emptyTalk = Talk();
        await Say(emptyTalk);
        await Fish();
        await Say(emptyTalk);
        await Expect("guide");
        var handIn = Talk();
        writes.RejectHandIn = true;
        try
        {
            await Say(handIn);
            throw new Exception("交鱼时未观察到包含库存、章节和回执的同一笔写入。");
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable)
        {
        }
        var receipt = await Say(handIn);
        await entities.DestroyAsync(id, stop);
        await players.LoadAsync(id, stop);
        if (!receipt.Equals(await Say(handIn)))
        {
            throw new Exception("交鱼读档后回执变化。");
        }
        var clearHint = await Say(Talk());
        if (!clearHint.ChapterDialogue.Contains("进暗泉"))
        {
            throw new Exception("交鱼后再次交谈应指向暗泉。");
        }
        await Expect("entrance");
        var bag = await calls.CallAsync<InventorySnapshot>(id, new GetInventory { OwnerBaseId = id }, stop);
        if (bag.Items.Single(i => i.ItemId == "fish").Quantity != 0)
        {
            throw new Exception("交鱼未准确扣除一条。");
        }
        await Expect("boss", "FirstDungeon");
        var challenge = services.Ids.GenId();
        var clear = new ConfirmedDungeonCleared { BaseId = id, EventId = challenge, SceneId = challenge, DungeonKey = "FirstDungeon" };
        await calls.CallAsync<QuestEventResult>(id, clear, stop);
        await Expect("return", "FirstDungeon");
        await Say(Talk("FirstDungeon"));
        await Expect("return");
        var final = await Say(Talk());
        await entities.DestroyAsync(id, stop);
        await players.LoadAsync(id, stop);
        await calls.CallAsync<QuestEventResult>(id, clear, stop);
        await Expect("none");
        if (final.ChapterDialogue.Length == 0 || !(await Say(Talk())).ChapterDialogue.Contains("桥灯还亮着"))
        {
            throw new Exception("完成后缺少角色专属对白。");
        }
        var other = await players.CreateAsync(stop);
        await Expect("guide", owner: other.Id);

        foreach (var completed in new[] { false, true })
        {
            var legacyId = services.Ids.GenId();
            await logic.InvokeAsync(async () =>
            {
                var state = new PlayerAttributesState(logic, schema) { SoulId = services.Ids.GenId() };
                state.Quests["meet_guide"] = new SavedQuestProgressState(logic, schema)
                {
                    Count = 1, StepIndex = completed ? 1 : 0, Completed = completed
                };
                state.Inventory["fish"] = 1;
                await persistence.Open(legacyId, Player.ArchiveType, state).SaveAsync(stop);
            }, stop);
            await players.LoadAsync(legacyId, stop);
            await Expect(completed ? "guide" : "fish", owner: legacyId);
            var legacyTalk = Talk();
            legacyTalk.BaseId = legacyId;
            await calls.CallAsync<QuestEventResult>(legacyId, legacyTalk, stop);
            await Expect(completed ? "entrance" : "fish", owner: legacyId);
        }
    }

    private sealed class HandInStore(IEntityArchiveStore inner) : IEntityArchiveStore
    {
        internal bool RejectHandIn { get; set; }
        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) => inner.ReadAsync(request, stop);
        public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            if (RejectHandIn && request.Fields.ContainsKey(PlayerAttributes.InventoryFieldNumber) &&
                request.Fields.ContainsKey(PlayerAttributes.BridgeStageFieldNumber) &&
                request.Fields.ContainsKey(PlayerAttributes.QuestEventsFieldNumber))
            {
                RejectHandIn = false;
                throw new RpcException(new Status(StatusCode.Unavailable, "交鱼归档失败"));
            }
            return inner.WriteAsync(request, stop);
        }
    }
}
