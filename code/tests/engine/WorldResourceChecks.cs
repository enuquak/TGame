using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class WorldResourceChecks
{
    internal static async Task RunAsync(TestServices services, string path, CancellationToken stop)
    {
        var original = TestNodes.LoadConfiguration();
        var published = new ServerConfiguration(path);
        await using var logic = new LogicThread(published);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var ids = services.Ids;
            var peer = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, ids, new MemoryEntityRouters(new RouterMember(peer, true)));
            var scenes = new SceneInstances(logic, ids, published.SceneSpace);
            var points = new SceneSinglePoints(logic, scenes, entities);
            var schema = BusinessPropertySchema.Create();

            async Task<SceneInstance> Open(SceneDefinition definition)
            {
                var scene = await points.OpenAsync(definition.Kind,
                    (id, instance) => new SceneSinglePoint(id, instance, logic, schema), stop);
                await ((SceneSinglePoint)scene.Entry!).InitializeResidentsAsync(definition, entities, stop);
                return scene;
            }
            static SceneResource Shoal(SceneInstance scene) =>
                scene.SnapshotMembers().OfType<SceneResource>().Single(p => p.Spawn.Key == "shoal");

            var old = await Open(original.MainScene!);
            var v1 = Shoal(old);
            var start = DateTimeOffset.UtcNow;
            var oldPoint = (SceneSinglePoint)old.Entry!;
            if (!oldPoint.TryConsume(v1, 1, start))
            {
                throw new Exception("原版鱼群无法采集。");
            }

            var world = await Open(published.MainScene!);
            var dungeon = await Open(published.DefaultDungeon!);
            var fish = Shoal(world);
            var other = Shoal(dungeon);
            var extra = world.SnapshotMembers().OfType<SceneResource>().Single(p => p.X == 1 && p.Y == 1);
            if ((v1.X, v1.Y, v1.Stock.Remaining) != (5, 1, 0) ||
                (fish.X, fish.Y, fish.Stock.Remaining) != (-1, 1, 1) ||
                (other.X, other.Y, other.Stock.Remaining) != (-4, -2, 1) ||
                fish.Spawn.AreaId.Length == 0 ||
                extra.Spawn.ResourceTemplate.Length == 0 ||
                extra.Spawn.Kind != SpawnKind.Fish ||
                extra.Spawn.ItemId != "fish")
            {
                throw new Exception("新旧场景、模板展开或同名资源的实例状态不匹配。");
            }

            var point = (SceneSinglePoint)world.Entry!;
            if (!point.TryConsume(fish, 1, start) ||
                point.TryConsume(fish, 1, start) ||
                point.TryConsume(fish, 1, start.AddSeconds(19)) ||
                !point.TryConsume(fish, 2, start.AddSeconds(20)) ||
                fish.Stock.Round != 2 ||
                other.Stock.Remaining != 1 ||
                v1.Stock.Round != 1)
            {
                throw new Exception("实际场景库存与并发争抢或补货边界不符。");
            }
            await points.CloseAsync(dungeon);
            await points.CloseAsync(world);
            await points.CloseAsync(old);
        }, stop);
    }
}
