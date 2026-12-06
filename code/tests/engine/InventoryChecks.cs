using Grpc.Core;
using TGame.Server.Logic.Properties;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class InventoryChecks
{
    private static async Task RejectAsync(Task call, StatusCode expected)
    {
        try
        {
            await call;
            throw new Exception($"预期 RPC 拒绝 {expected}。");
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var mongo = new MemoryArchiveCommands();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loseAck = false;
        var collection = new EntityStorageOptions().CollectionName;
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, async (command, token) =>
        {
            var result = await mongo.ExecuteAsync(command, token);
            if (loseAck && command.GetValue("findAndModify", "").AsString == collection &&
                command["update"].AsBsonDocument.Contains("$currentDate"))
            {
                var stored = result["value"].AsBsonDocument;
                var fact = stored[MongoEntityArchiveStore.HarvestFacts].AsBsonDocument.Values.Single().AsBsonDocument;
                if (!fact["gameAt"].IsBsonDateTime || stored.Contains(MongoEntityArchiveStore.PendingHarvest) ||
                    !stored[MongoEntityArchiveStore.LastHarvestGameAt].Equals(fact["gameAt"]))
                {
                    throw new Exception("库存确认时应同时记录本次采集的服务器时间并结束预登记。");
                }
                loseAck = false;
                written.SetResult();
                await release.Task.WaitAsync(token);
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟写入后的确认丢失"));
            }

            return result;
        });
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var methods = new EntityMethods();
        InventoryProtocol.Bind(methods, config);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var player = await players.CreateAsync(stop);
        var catalog = await calls.CallAsync<ItemCatalog>(player.Id, new GetItemCatalog(), stop);
        if (catalog.Names["wood"] != "原木" || catalog.Names["grass"] != "草料" || catalog.Names["fish"] != "鲜鱼")
        {
            throw new Exception("目录 RPC 应返回 YAML 中的物品标识和显示名。");
        }

        var archivedId = services.Ids.GenId();
        await logic.InvokeAsync(async () =>
        {
            var schema = BusinessPropertySchema.Create();
            var attributes = new PlayerAttributesState(logic, schema);
            attributes.SoulId = services.Ids.GenId();
            attributes.Inventory["wood"] = 7;
            attributes.Settlements["legacy-harvest"] = new SavedSettlementState(logic, schema)
            {
                ItemId = "wood", Quantity = 7, BalanceAfter = 7
            };
            await persistence.Open(archivedId, Player.ArchiveType, attributes).SaveAsync(stop);
        }, stop);
        var oldPlayer = await players.LoadAsync(archivedId, stop);
        await logic.InvokeAsync(() =>
        {
            if (oldPlayer.Level != 1 || oldPlayer.Experience != 0)
            {
                throw new Exception("缺少等级属性的旧档应按 1 级、0 经验读取。");
            }
            return Task.CompletedTask;
        }, stop);
        var query = new GetInventory { OwnerBaseId = archivedId };
        var inventory = await calls.CallAsync<InventorySnapshot>(archivedId, query, stop);
        var stack = inventory.Items.Single();
        if (stack.ItemId != "wood" ||
            stack.Quantity != 7 ||
            stack.DisplayName != catalog.Names[stack.ItemId] ||
            inventory.BaseId != archivedId ||
            inventory.ArchiveVersion != 1)
        {
            throw new Exception("背包快照与角色存档不符。");
        }

        var empty = await calls.CallAsync<InventorySnapshot>(player.Id, new GetInventory { OwnerBaseId = player.Id }, stop);
        if (empty.Items.Count != 0)
        {
            throw new Exception("新角色背包应为空。");
        }

        try
        {
            await calls.CallAsync<InventorySnapshot>(player.Id, query, stop);
            throw new Exception("错误归属的查询取得了背包。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.PermissionDenied)
        {
        }

        var grant = new ApplyResourceSettlement
        {
            SettlementId = services.Ids.GenId(), BaseId = archivedId, ItemId = stack.ItemId, Quantity = 3
        };
        Task<SettlementReceipt> Deliver(ApplyResourceSettlement value) =>
            calls.CallAsync<SettlementReceipt>(archivedId, value, stop);

        var historical = grant.Clone();
        historical.SettlementId = "legacy-harvest";
        historical.Quantity = 7;
        if ((await Deliver(historical)).Combat.Level != 1)
        {
            throw new Exception("旧采集收据重投不应补发经验。");
        }

        loseAck = true;
        var first = Deliver(grant);
        await written.Task.WaitAsync(stop);
        var retry = Deliver(grant);
        try
        {
            await logic.InvokeAsync(() => Task.CompletedTask, stop);
            if (first.IsCompleted || retry.IsCompleted)
            {
                throw new Exception("写入待确认时已返回结算成功。");
            }
        }
        finally
        {
            release.TrySetResult();
        }

        await RejectAsync(first, StatusCode.Unavailable);
        var receipt = await retry;
        if (receipt.BalanceAfter != 10 || receipt.SettlementId != grant.SettlementId || receipt.Quantity != grant.Quantity)
        {
            throw new Exception("重投返回了错误的结算记录。");
        }

        var invalid = grant.Clone();
        invalid.Quantity++;
        await RejectAsync(Deliver(invalid), StatusCode.AlreadyExists);
        invalid.BaseId = player.Id;
        await RejectAsync(Deliver(invalid), StatusCode.PermissionDenied);
        invalid.BaseId = archivedId;
        invalid.SettlementId = services.Ids.GenId();
        invalid.ItemId = "unknown";
        await RejectAsync(Deliver(invalid), StatusCode.InvalidArgument);
        await entities.DestroyAsync(archivedId, stop);
        var loaded = await players.LoadAsync(archivedId, stop);
        var replay = await Deliver(grant);
        var restored = await calls.CallAsync<InventorySnapshot>(archivedId, query, stop);
        if (receipt.Combat.Level != 2 || receipt.Combat.BaseAttack != config.Levels[2].BaseAttack ||
            !receipt.Equals(replay) || restored.Items.Single().Quantity != 10)
        {
            throw new Exception("角色恢复后没有同时恢复原始收据和库存。");
        }

        await logic.InvokeAsync(() =>
        {
            if (loaded.Level != 2 || loaded.Experience != 1)
            {
                throw new Exception("恢复或重复结算改变了等级或剩余经验。");
            }
            return Task.CompletedTask;
        }, stop);

        var gift = new GameLetter { Id = "welcome/" + archivedId, ItemId = "fish", Quantity = 1 };
        await logic.InvokeAsync(() => loaded.GrantMailAsync(gift, config, stop), stop);
        await entities.DestroyAsync(archivedId, stop);
        loaded = await players.LoadAsync(archivedId, stop);
        await logic.InvokeAsync(async () =>
        {
            await loaded.GrantMailAsync(gift, config, stop);
            var inboxItems = await loaded.ReadInventoryAsync(loaded.Id, config, stop);
            if (inboxItems.Items.Single(item => item.ItemId == "fish").Quantity != 1 ||
                loaded.Level != 2 || loaded.Experience != 1)
            {
                throw new Exception("邮件重投只能给一份附件，并应保留原采集经验。");
            }
        }, stop);

        var exact = grant.Clone();
        exact.SettlementId = services.Ids.GenId();
        exact.Quantity = config.Levels[2].RequiredExperience - 1;
        var atThreshold = await Deliver(exact);
        if (atThreshold.Combat.Level != config.Levels.Count)
        {
            throw new Exception("经验恰好等于门槛时应立即升级。");
        }
        exact.SettlementId = services.Ids.GenId();
        exact.Quantity = 1;
        await Deliver(exact);
        await logic.InvokeAsync(() =>
        {
            if (loaded.Level != config.Levels.Count || loaded.Experience != 0)
            {
                throw new Exception("恰好到达门槛后应升至满级，继续采集应保留零经验。");
            }
            return Task.CompletedTask;
        }, stop);

        grant.BaseId = player.Id;
        grant.Quantity = long.MaxValue;
        var capped = await calls.CallAsync<SettlementReceipt>(player.Id, grant, stop);
        await logic.InvokeAsync(() =>
        {
            if (capped.Combat.Level != config.Levels.Count || player.Experience != 0)
            {
                throw new Exception("跨多级奖励未正确封顶。");
            }
            return Task.CompletedTask;
        }, stop);
    }
}
