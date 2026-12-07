using System.Threading.Channels;
using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;
using YamlDotNet.Serialization;

internal static class ConfiguredSceneChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var host = new ServerProcess(ProcessType.SceneSvr, 1);
        var configuration = CreateConfiguration(host);
        await using var logic = new LogicThread(configuration);
        logic.Start();
        await logic.InvokeAsync(() => CheckAsync(services, logic, configuration, host, deadline.Token), deadline.Token);
    }

    private static async Task CheckAsync(TestServices services, LogicThread logic, ServerConfiguration configuration,
        ServerProcess host, CancellationToken stop)
    {
        var main = configuration.MainScene!;
        var peer = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var routers = new MemoryEntityRouters();
        var scenes = new SceneInstances(logic, services.Ids);
        var entities = new EntityManager(logic, services.Ids, routers);
        var points = new SceneSinglePoints(logic, scenes, entities);
        var schema = BusinessPropertySchema.Create();
        var directory = new MemoryDirectory();
        var clock = new ServerClock();
        clock.ApplyOffset(TimeSpan.FromDays(1));
        ConfiguredScenes NewHost() => new(logic, points, directory, configuration, host, schema, routers, entities, services.Log, clock);
        var opened = new List<SceneLocation>();
        var residentIds = new HashSet<string>();
        directory.CheckLive = (definition, location) =>
        {
            logic.VerifyAccess();
            var scene = scenes.Find(location.SceneId);
            if (definition.Host != host.Name ||
                scene?.Kind != definition.Kind ||
                scene.Entry?.Id != location.EntryId ||
                !routers.Contains(peer, location.EntryId))
            {
                throw new Exception("发布和撤销入口时必须仍持有本机场景和 Router 登记。");
            }
        };

        using var firstStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var nextStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var first = NewHost().RunAsync(firstStop.Token);
        Task next = Task.CompletedTask;
        try
        {
            // Base 先启动：第一次查询缺失，Router 出现并确认后，同一目录可重新查询。
            await logic.InvokeAsync(() => Task.CompletedTask, stop);
            if (first.IsCompleted || await directory.ResolveAsync(main, stop) is not null)
            {
                throw new Exception("Router 未发现时场景应继续等待。");
            }

            var registering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failOnce = true;
            routers.BeforeRegister = (_, token) =>
            {
                if (failOnce)
                {
                    failOnce = false;
                    throw new RpcException(new Status(StatusCode.Unavailable, "暂不可用"));
                }

                registering.TrySetResult();
                return confirm.Task.WaitAsync(token);
            };
            routers.SetMembers(new RouterMember(peer, true));
            await registering.Task.WaitAsync(stop);
            if (directory.Published.Reader.TryPeek(out _))
            {
                throw new Exception("Router 应答前发布了场景入口。");
            }

            confirm.SetResult();
            var checkedRefill = false;
            async Task ReadLocalScenesAsync()
            {
                var expected = configuration.Scenes.Values.Where(scene => scene.Host == host.Name).ToHashSet();
                while (expected.Count > 0)
                {
                    var (definition, location) = await directory.Published.Reader.ReadAsync(stop);
                    if (!expected.Remove(definition) || opened.Contains(location))
                    {
                        throw new Exception("场景重复发布或复用了旧入口。");
                    }
                    opened.Add(location);
                    var instance = scenes.Find(location.SceneId)!;
                    var point = (SceneSinglePoint)instance.Entry!;
                    await point.InitializeResidentsAsync(definition, entities, stop);
                    var residents = instance.SnapshotMembers().OfType<SpawnedResident>().ToArray();
                    if (residents.Length != definition.Spawns.Count)
                    {
                        throw new Exception("重复初始化改变了居民数量。");
                    }
                    if (residents.Length > 0)
                    {
                        var observer = await entities.CreateAsync(id => new PlayerSoul(id, services.Ids.GenId(), logic, services.Ids));
                        observer.EnterScene(instance);
                        if (!residents.ToHashSet<SceneMember>().SetEquals(instance.VisibleTo(observer.Id)))
                        {
                            throw new Exception("出生点可见的实体与本场景居民不匹配。");
                        }
                        await observer.Visit.ReportPositionAsync(observer.Visit.Version, _ => Task.FromResult((100, 100)));
                        if (instance.VisibleTo(observer.Id).Count != 0)
                        {
                            throw new Exception("离开视野后仍能观察到原居民。");
                        }
                        await entities.DestroyAsync(observer.Id);
                    }
                    if (!checkedRefill && residents.OfType<SceneResource>().FirstOrDefault() is { } resource)
                    {
                        checkedRefill = true;
                        var round = resource.Stock.Round;
                        long ExpectedRefillAt() => clock.GetUtcNow().AddSeconds(resource.Spawn.RefillSeconds).ToUnixTimeMilliseconds();
                        var before = ExpectedRefillAt();
                        await HarvestChecks.RunAsync(point, entities, logic, services.Ids);
                        if (resource.Stock.Remaining != 0 ||
                            resource.Stock.RefillAtUnixMs < before ||
                            resource.Stock.RefillAtUnixMs > ExpectedRefillAt())
                        {
                            throw new Exception("采尽资源时没有按场景游戏钟记录绝对补货时间。");
                        }
                        var saved = point.Properties.CaptureFull();
                        var copy = new SceneSinglePoint(point.Id, instance, logic, schema);
                        copy.Properties.RestoreFull(saved);
                        var restored = copy.Properties.ResourceStocks[resource.Spawn.Key];
                        if (restored.RefillAtUnixMs != resource.Stock.RefillAtUnixMs || restored.Round != round || restored.Remaining != 0)
                        {
                            throw new Exception("迁移后耗尽轮次或截止时间丢失。");
                        }
                        // 让补货循环挂好定时器后跳过多个间隔，此后不再通过采集或查看触发补货。
                        await Task.Yield();
                        clock.ApplyOffset(TimeSpan.FromDays(2));
                        while (resource.Stock.Remaining == 0)
                        {
                            await Task.Delay(20, stop);
                        }
                        if (resource.Stock.Round != round + 1 ||
                            resource.Stock.Remaining != resource.Spawn.Capacity ||
                            resource.Stock.RefillAtUnixMs != 0)
                        {
                            throw new Exception("服务端补充时没有正确推进轮次。");
                        }

                        clock.ApplyOffset(TimeSpan.FromTicks(DateTime.MaxValue.Ticks));
                        if (!point.TryConsume(resource, round + 1, clock.GetUtcNow()) ||
                            resource.Stock.RefillAtUnixMs <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                        {
                            throw new Exception("游戏钟达到 UTC 上限时仍应记住尚未到期的下一次补货。");
                        }
                    }
                    foreach (var resident in residents)
                    {
                        if (resident.Spawn.Kind == SpawnKind.Monster && resident is not SceneMonster)
                        {
                            throw new Exception("Monster 生成点创建了错误的实体类型。");
                        }
                        if (!residentIds.Add(resident.Id) ||
                            !routers.Contains(peer, resident.Id) ||
                            !definition.Spawns.Contains(resident.Spawn))
                        {
                            throw new Exception("生成点必须具有独立 ID、配置和 Router 登记。");
                        }
                    }
                }
            }

            await ReadLocalScenesAsync();
            var previous = await directory.ResolveAsync(main, stop);
            if (previous is null)
            {
                throw new Exception("Base 后启动时应能直接查到主场景。");
            }

            // 模拟旧进程失去占号、新代际重发。旧租约随后才得到释放。
            directory.Expire();
            if (await directory.ResolveAsync(main, stop) is not null)
            {
                throw new Exception("失效的主场景仍可发现。");
            }

            next = NewHost().RunAsync(nextStop.Token);
            await ReadLocalScenesAsync();
            var current = await directory.ResolveAsync(main, stop);
            firstStop.Cancel();
            await first.WaitAsync(stop);
            if (current is null || previous == current || await directory.ResolveAsync(main, stop) != current)
            {
                throw new Exception("撤销旧租约后新入口丢失。");
            }

            // 两个本机实例均已开放，但第二次发布失败，宿主应撤销第一个并关闭两者。
            var attempts = new List<SceneLocation>();
            var failing = new MemoryDirectory { CheckLive = directory.CheckLive };
            failing.BeforePublish = location =>
            {
                attempts.Add(location);
                if (attempts.Count == 2)
                {
                    throw new IOException("模拟目录发布失败。");
                }
            };
            var partial = new ConfiguredScenes(logic, points, failing, configuration, host, schema, routers, entities, services.Log);
            try
            {
                await partial.RunAsync(stop).WaitAsync(stop);
                throw new Exception("场景发布失败应向宿主报告。");
            }
            catch (IOException) when (attempts.Count == 2)
            {
                if (failing.LeaseCount != 0 ||
                    attempts.Any(location => scenes.Find(location.SceneId) is not null || routers.Contains(peer, location.EntryId)))
                {
                    throw new Exception("部分启动失败后未清理全部本机场景。");
                }
            }

            // 关闭逻辑线程入口后，只能在已接纳的根任务内撤销与销毁。
            _ = logic.StopAsync();
        }
        finally
        {
            firstStop.Cancel();
            nextStop.Cancel();
            await Task.WhenAll(first, next).WaitAsync(stop);
        }

        if (await directory.ResolveAsync(main, stop) is not null ||
            directory.LeaseCount != 0 ||
            residentIds.Any(id => entities.Find(id) is not null || routers.Contains(peer, id)) ||
            opened.Any(location => scenes.Find(location.SceneId) is not null || routers.Contains(peer, location.EntryId)))
        {
            throw new Exception("停机后残留了目录租约、场景或 Router 登记。");
        }
    }

    internal static ServerConfiguration CreateConfiguration(ServerProcess host)
    {
        const string main = "CheckWorld";
        const int refillSeconds = 60;
        var document = ConfigurationFixture.CreateDocument();
        var other = new ServerProcess(ProcessType.SceneSvr, 2);
        document["mainScene"] = main;
        document["items"] = new { wood = "原木", grass = "草料", fish = "鲜鱼" };
        document["scenes"] = new Dictionary<string, object>
        {
            [main] = new { kind = nameof(SceneKind.World), host = host.Name,
                spawns = new[] { new { key = "guide", kind = nameof(SpawnKind.Npc), name = "守桥人", x = -3, y = -2 } } },
            ["CheckDungeon"] = new { kind = nameof(SceneKind.Dungeon), host = host.Name,
                resourceAreas = new { bank = new { name = "河岸", min = new { x = -6, y = -3 }, max = new { x = 1, y = 1 } } },
                resourceTemplates = new { pool = new { name = "暗泉鱼群", kind = "Fish", itemId = "fish", refillSeconds, capacity = 1 } },
                spawns = new object[] {
                    new { key = "emberling", itemId = "", capacity = 0, refillSeconds = 1, kind = nameof(SpawnKind.Monster), name = "余烬兽", x = 3, y = 2 },
                    new { key = "pine", itemId = "wood", capacity = 1, refillSeconds, kind = nameof(SpawnKind.Tree), name = "岩根木", x = -3, y = 2 },
                    new { key = "reed", itemId = "grass", capacity = 1, refillSeconds, kind = nameof(SpawnKind.Grass), name = "洞蕨", x = 1, y = -3 },
                    new { key = "shoal", resourceTemplate = "pool", areaId = "bank", x = -4, y = -2 }
                } },
            ["RemoteWorld"] = new { kind = nameof(SceneKind.World), host = other.Name }
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));
            return new ServerConfiguration(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal sealed class MemoryDirectory : ISceneDirectory
    {
        internal MemoryWorldCheckpoints Checkpoints { get; } = new();
        private readonly Dictionary<SceneDefinition, Lease> current = [];
        internal Channel<(SceneDefinition, SceneLocation)> Published { get; } =
            Channel.CreateUnbounded<(SceneDefinition, SceneLocation)>();
        internal Action<SceneDefinition, SceneLocation>? CheckLive { get; set; }
        internal Action<SceneLocation>? BeforePublish { get; set; }
        internal int LeaseCount { get; private set; }

        internal void Expire() => current.Clear();

        public Task<IAsyncDisposable> PublishAsync(SceneDefinition definition, SceneLocation location, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            CheckLive?.Invoke(definition, location);
            BeforePublish?.Invoke(location);
            var lease = new Lease(this, definition, location);
            current.Add(definition, lease);
            LeaseCount++;
            Published.Writer.TryWrite((definition, location));
            return Task.FromResult<IAsyncDisposable>(lease);
        }

        public Task<SceneLocation?> ResolveAsync(SceneDefinition definition, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            return Task.FromResult(current.GetValueOrDefault(definition)?.Location);
        }

        private sealed class Lease(MemoryDirectory owner, SceneDefinition definition, SceneLocation location) : IAsyncDisposable
        {
            internal SceneLocation Location => location;

            public ValueTask DisposeAsync()
            {
                owner.CheckLive?.Invoke(definition, location);
                if (owner.current.GetValueOrDefault(definition) == this)
                {
                    owner.current.Remove(definition);
                }
                owner.LeaseCount--;
                return ValueTask.CompletedTask;
            }
        }
    }
}
