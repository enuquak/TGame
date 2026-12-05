using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class WorldPartitionChecks
{
    internal static async Task RunAsync(TestServices services)
    {
        var config = TestNodes.LoadConfiguration();
        await services.Ids.InitializeAsync();
        await using var logic = new LogicThread(config);
        logic.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await logic.InvokeAsync(async () =>
        {
            var host = new ServerProcess(ProcessType.SceneSvr, 1);
            var peer = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var routers = new MemoryEntityRouters(new RouterMember(peer, true));
            var entities = new EntityManager(logic, services.Ids, routers);
            var scenes = new SceneInstances(logic, services.Ids, config.SceneSpace);
            var directory = new ConfiguredSceneChecks.MemoryDirectory();
            var points = new SceneSinglePoints(logic, scenes, entities);
            var hosted = new ConfiguredScenes(logic, points, directory, config, host,
                BusinessPropertySchema.Create(), routers, entities, services.Log);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var running = hosted.RunAsync(stop.Token);
            try
            {
                SceneInstance? world = null;
                foreach (var definition in config.Scenes.Values)
                {
                    var (_, location) = await directory.Published.Reader.ReadAsync(stop.Token);
                    var scene = scenes.Find(location.SceneId)!;
                    if (scene.Kind == SceneKind.World)
                    {
                        world = scene;
                    }
                    else if (scene.Partitions != null)
                    {
                        throw new Exception("Dungeon acquired a partition scheduler.");
                    }
                }

                var topology = world!.Partitions!;
                var split = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var merge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                topology.Changed += change =>
                {
                    Console.WriteLine($"WORLD_PARTITION_CHANGED rev={change.Revision} count={topology.Blocks.Count}");
                    if (change.Added.Count == 2)
                    {
                        split.TrySetResult();
                    }
                    else
                    {
                        merge.TrySetResult();
                    }
                };
                var player = await entities.CreateAsync(id => new PlayerSoul(id, services.Ids.GenId(), logic, services.Ids));
                player.EnterScene(world);
                await split.Task.WaitAsync(stop.Token);
                var visible = world.VisibleTo(player.Id).OfType<SpawnedResident>().ToArray();
                if (visible.Length != config.MainScene!.Spawns.Count ||
                    visible.Select(actor => topology.Locate(actor.X, actor.Y)).Distinct().Count() != 2)
                {
                    throw new Exception("Player lost residents across the new partition boundary.");
                }
                CheckMovement(world, player, visible);
                player.TryLeaveScene(world.Id, player.Visit.Version);
                await merge.Task.WaitAsync(stop.Token);
                if (topology.Blocks.Single().Id == 1 || topology.Revision != 3)
                {
                    throw new Exception("Cold siblings must merge with a fresh identity.");
                }
            }
            finally
            {
                stop.Cancel();
                try
                {
                    await running;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
            }
        }, timeout.Token);
        Console.WriteLine("PASS configured World automatic split, AOI and merge; Dungeon excluded.");
    }

    private sealed class MovementClock : TimeProvider
    {
        internal long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private static void CheckMovement(SceneInstance world, PlayerSoul player, SpawnedResident[] residents)
    {
        var clock = new MovementClock();
        var seenBlocks = new HashSet<long>();
        // 向地图两侧走出视野再折返，逐步比对双方 AOI 和几何真值。
        long sequence = 0;
        foreach (var direction in new[] { -1, 1, 1 })
        {
            for (int step = 0; step < world.Space.VisibleRadius * 2; step++)
            {
                clock.Now += TimeSpan.FromMilliseconds(world.Space.MoveIntervalMilliseconds).Ticks;
                player.Visit.Move(direction, 0, ++sequence, world.Space, clock, (SceneSinglePoint)world.Entry!);
                seenBlocks.Add(world.Partitions!.Locate(player.X, player.Y));
                foreach (var resident in residents)
                {
                    long dx = player.X - resident.X;
                    long dy = player.Y - resident.Y;
                    bool expected = dx * dx + dy * dy <= (long)world.Space.VisibleRadius * world.Space.VisibleRadius;
                    if (world.VisibleTo(player.Id).Contains(resident) != expected ||
                        world.VisibleTo(resident.Id).Contains(player) != expected)
                    {
                        throw new Exception("Moving between blocks left an incorrect AOI pair.");
                    }
                }
            }
        }
        if (seenBlocks.Count < 2)
        {
            throw new Exception("Movement never crossed a partition boundary.");
        }
    }
}
