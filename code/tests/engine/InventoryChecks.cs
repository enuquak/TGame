using Grpc.Core;
using TGame.Server.Logic.Properties;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class InventoryChecks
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
            var attributes = new PlayerAttributesState(logic, BusinessPropertySchema.Create());
            attributes.SoulId = services.Ids.GenId();
            attributes.Inventory["wood"] = 7;
            await persistence.Open(archivedId, Player.ArchiveType, attributes).SaveAsync(stop);
        }, stop);
        await players.LoadAsync(archivedId, stop);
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
    }
}
