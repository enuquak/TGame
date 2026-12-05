using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class SceneViewChecks
{
    internal static async Task RunAsync(TestServices services, string mode)
    {
        var ids = services.Ids;
        await ids.InitializeAsync();
        var configuration = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(configuration);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var scenes = new SceneInstances(logic, ids, configuration.SceneSpace);
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, ids, new MemoryEntityRouters(new RouterMember(router, true)));
            var points = new SceneSinglePoints(logic, scenes, entities);
            var schema = BusinessPropertySchema.Create();
            SceneSinglePoint Point(string id, SceneInstance scene) => new(id, scene, logic, schema);
            var world = await points.OpenAsync(SceneKind.World, Point);
            var dungeon = await points.OpenAsync(SceneKind.Dungeon, Point);
            var first = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
            var second = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
            first.EnterScene(world);
            second.EnterScene(dungeon);

            if (world.VisibleTo(first.Id).Count != 0 || dungeon.VisibleTo(second.Id).Count != 0)
            {
                throw new Exception("Members of different scenes must be isolated.");
            }

            var third = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
            third.EnterScene(world);
            var radius = world.Space.VisibleRadius;
            await Position(third, radius, 0);
            if (world.VisibleTo(first.Id).Single() != third || world.VisibleTo(third.Id).Single() != first)
            {
                throw new Exception("Both observers must see the other actor at the inclusive radius.");
            }

            await Position(third, radius, 1);
            if (world.VisibleTo(first.Id).Count != 0 || world.VisibleTo(third.Id).Count != 0)
            {
                throw new Exception("A position outside the circle must leave both views.");
            }

            if (mode == "--aoi-edges")
            {
                world.ReadVisibilityChanges(first.Id, null, out var cursor, out _);
                await Position(third, 0, 1);
                await Position(third, 0, 2);
                await Position(third, radius + 1, 0);
                await Position(third, radius + 2, 0);
                await Position(third, 0, 0);
                await entities.DestroyAsync(third.Id);
                var changes = world.ReadVisibilityChanges(first.Id, cursor, out var end, out var reset);
                if (reset ||
                    !changes.Select(item => item.Entered).SequenceEqual([true, false, true, false]) ||
                    changes.Any(item => item.ActorId != third.Id) ||
                    end != cursor + 4 ||
                    world.VisibleTo(first.Id).Count != 0)
                {
                    throw new Exception("Expected ordered, distinct edges including a final destruction leave.");
                }
            }

            await points.CloseAsync(world);
            await points.CloseAsync(dungeon);
        });
    }

    private static Task<bool> Position(PlayerSoul soul, int x, int y) =>
        soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((x, y)));
}
