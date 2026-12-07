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
            CheckPolicy(logic);
            var host = new ServerProcess(ProcessType.SceneSvr, 1);
            var peer = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var routers = new MemoryEntityRouters(new RouterMember(peer, true));
            var entities = new EntityManager(logic, services.Ids, routers);
            var scenes = new SceneInstances(logic, services.Ids, config.SceneSpace);
            var directory = new ConfiguredSceneChecks.MemoryDirectory();
            var points = new SceneSinglePoints(logic, scenes, entities);
            var hosted = new ConfiguredScenes(logic, points, directory, config, host,
                BusinessPropertySchema.Create(), routers, entities, log: services.Log, checkpoints: directory.Checkpoints);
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
                var outline = SceneViewService.ReadWorldBlocks(player);
                var occupied = outline.Blocks.Single(block => block.MinX <= player.X && player.X < block.MaxX &&
                    block.MinY <= player.Y && player.Y < block.MaxY);
                if (outline.Blocks.Count != 2 ||
                    outline.Revision != topology.Revision ||
                    outline.CurrentBlock != occupied.Id ||
                    occupied.Epoch != 1)
                {
                    throw new Exception("World overlay lost a live block, boundary or ownership epoch.");
                }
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
        Console.WriteLine("PASS configured World automatic split, boundary AOI, merge, capacity and lease veto; Dungeon excluded.");
    }

    private sealed class Resident(string id, int x, int y) : SceneMember(id), ISceneVisible
    {
        public string Name => Id;
        public string Kind => nameof(Resident);
        public int X => x;
        public int Y => y;
    }

    private static void CheckPolicy(LogicThread logic)
    {
        var space = new SceneSpaceOptions
        {
            HalfExtent = 9,
            WorldPartitions = new WorldPartitionOptions
            {
                CellSize = 4, SampleMilliseconds = 1, SplitResidents = 3, MergeResidents = 2,
                HotSamples = 2, ColdSamples = 2, CooldownSamples = 2, MaxBlocks = 2
            }
        };
        var topology = new WorldPartitions(logic, space);
        var actors = new List<Resident>();
        void Add(int x)
        {
            var actor = new Resident((actors.Count + 1).ToString(), x, 0);
            actors.Add(actor);
            topology.Track(actor, actor);
        }
        void Sample(int count, int blocks)
        {
            for (var index = 0; index < count; index++)
            {
                topology.Sample();
                if (topology.Blocks.Count != blocks)
                {
                    throw new Exception($"Unexpected topology after sample {index}, expected {blocks} blocks.");
                }
            }
        }

        Add(-1);
        Add(-2);
        Add(-3);
        Sample(3, 1); // 同一负坐标格内的热点无法拆开。
        topology.Remove(actors[2]);
        Sample(1, 1); // 短暂降温重置热窗口。
        Add(0);
        Sample(1, 1);
        topology.CanChange = _ => false;
        Sample(1, 1);
        topology.CanChange = null;
        Sample(1, 2);
        var blocks = topology.Blocks;
        for (var x = -space.HalfExtent; x <= space.HalfExtent; x++)
        {
            for (var y = -space.HalfExtent; y <= space.HalfExtent; y++)
            {
                long cx = (long)Math.Floor(x / 4d);
                long cy = (long)Math.Floor(y / 4d);
                if (blocks.Single(block => block.Contains(cx, cy)).Id != topology.Locate(x, y))
                {
                    throw new Exception("Invalid coverage at world edge or signed grid boundary.");
                }
            }
        }
        Add(-8);
        Sample(5, 2); // 左块已热且可再分，但容量已满。
        topology.Remove(actors[^1]);
        topology.Remove(actors[0]);
        Sample(1, 2);
        topology.CanChange = block => block.Id != blocks[0].Id;
        Sample(2, 2); // 单侧正在交接，整组合并必须被否决。
        topology.CanChange = null;
        Sample(1, 1);
        Add(8);
        Sample(3, 1); // 两次冷却采样，再累计一次热采样。
        Sample(1, 2);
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
