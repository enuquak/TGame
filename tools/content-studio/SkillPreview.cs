using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

static class SkillPreview
{
    private sealed class Clock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    public static async Task<object> RunAsync(ServerConfiguration config, string scene, string target, int level, bool rangeCheck)
    {
        if (!config.Scenes.TryGetValue(scene, out var definition))
        {
            throw new InvalidDataException("请选择已定义的场景。");
        }
        var spawn = definition.Spawns.SingleOrDefault(item => item.Kind == SpawnKind.Monster && item.Key == target)
            ?? throw new InvalidDataException("请选择场景中的怪物生成点。");
        await using var runtime = new PreviewRuntime(config);
        await runtime.StartAsync();
        var trace = new List<object>();
        await runtime.Logic.InvokeAsync(async () =>
        {
            var scenes = new SceneInstances(runtime.Logic, runtime.Ids, config.SceneSpace);
            var points = new SceneSinglePoints(runtime.Logic, scenes, runtime.Entities);
            var instance = await points.OpenAsync(definition.Kind, (id, area) =>
                new SceneSinglePoint(id, area, runtime.Logic, BusinessPropertySchema.Create()));
            try
            {
                await ((SceneSinglePoint)instance.Entry!).InitializeResidentsAsync(definition, runtime.Entities, default);
                var player = await runtime.Entities.CreateAsync(id => new PlayerSoul(id, runtime.Ids.GenId(), runtime.Logic, runtime.Ids));
                if (!config.Levels.TryGetValue(level, out var stats))
                {
                    throw new InvalidDataException("等级不存在。");
                }
                player.ApplyCombatStats(new PlayerCombatStats { Level = level, BaseAttack = stats.BaseAttack });
                player.EnterScene(instance, "", "预演角色");
                var visit = player.Visit;
                await visit.ReportPositionAsync(visit.Version, _ => Task.FromResult((spawn.X, spawn.Y)));
                var monster = instance.VisibleTo(player.Id).OfType<SceneMonster>().Single(item => item.Spawn.Key == target);
                var clock = new Clock();
                var request = new AttackTarget { SoulId = player.Id, SceneId = instance.Id, TargetId = monster.Id, Version = visit.Version };
                void Strike(long seq, string action)
                {
                    request.Sequence = seq;
                    var result = visit.Attack(player, request, clock);
                    trace.Add(new { ms = clock.Milliseconds, sequence = seq, action, result.Reason, result.Hit, result.Dead, result.Hp, result.MaxHp });
                }
                if (rangeCheck)
                {
                    var distance = (long)config.SceneSpace.AttackRange + 1;
                    var extent = config.SceneSpace.HalfExtent;
                    var candidates = new (long X, long Y)[] { (spawn.X + distance, spawn.Y), (spawn.X - distance, spawn.Y),
                        (spawn.X, spawn.Y + distance), (spawn.X, spawn.Y - distance) };
                    var cells = candidates.Where(cell => Math.Abs(cell.X) <= extent && Math.Abs(cell.Y) <= extent)
                        .Select(cell => new GridCell((int)cell.X, (int)cell.Y)).Where(cell => !definition.BlockedCells.Contains(cell)).ToArray();
                    if (cells.Length == 0)
                    {
                        throw new InvalidDataException("场景中没有可用的轴向越界预演点。");
                    }
                    await visit.ReportPositionAsync(visit.Version, _ => Task.FromResult((cells[0].X, cells[0].Y)));
                    Strike(1, "距离 " + distance + " 格");
                    return;
                }
                Strike(1, "第一击");
                Strike(2, "立即再击");
                clock.Milliseconds += config.SceneSpace.AttackIntervalMilliseconds;
                Strike(3, "第二击");
                clock.Milliseconds += config.SceneSpace.AttackIntervalMilliseconds;
                Strike(4, "第三击");
                Strike(4, "重放第三击");
            }
            finally
            {
                await points.CloseAsync(instance);
            }
        });
        return new { trace };
    }
}
