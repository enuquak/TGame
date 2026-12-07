using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class ConfiguredScenes(LogicThread logic, SceneSinglePoints points, ISceneDirectory directory,
    ServerConfiguration configuration, ServerProcess host, PropertySchema schema, IEntityRouters routers, EntityManager entities,
    GameLog log, TimeProvider? clock = null, WorldBlockTransport? worldTransport = null,
    WorldCoordinatorRpc? coordinatorRpc = null, IEntityCalls? questCalls = null, DockPayments? dockPayments = null,
    IWorldCheckpointStore? checkpoints = null)
{
    private static readonly TimeSpan RegistrationRetry = TimeSpan.FromSeconds(1);
    private readonly Lock gate = new();
    private Task? lifetime;
    private DungeonClearDelivery? clears;

    public Task RunAsync(CancellationToken stop)
    {
        lock (gate)
        {
            return lifetime ??= logic.InvokeAsync(() => RunHostedAsync(stop), stop);
        }
    }

    private async Task RunHostedAsync(CancellationToken stop)
    {
        using var group = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var running = new List<Task>();
        if (questCalls != null && configuration.Scenes.Values.Any(s => s.Host == host.Name && configuration.Encounters.ContainsKey(s.Name)))
        {
            clears = new DungeonClearDelivery(questCalls);
            running.Add(clears.RunAsync(group.Token));
        }
        foreach (var definition in configuration.Scenes.Values)
        {
            if (definition.Host == host.Name)
            {
                running.Add(RunSceneAsync(definition, group));
            }
        }

        await Task.WhenAll(running);
    }

    private async Task RunSceneAsync(SceneDefinition definition, CancellationTokenSource group)
    {
        var stop = group.Token;
        try
        {
            var scene = await OpenAsync(definition.Kind, stop);
            try
            {
                var point = (SceneSinglePoint)scene.Entry!;
                if (definition.Access == DungeonAccess.Private)
                {
                    point.Yard = definition.Yard;
                    var pool = new PrivateChallenges(definition, OpenAsync, points, InitializeAsync, entities, TimeProvider.System, log, stop);
                    point.Challenges = pool;
                    await using var listing = await directory.PublishAsync(definition, new SceneLocation(scene.Id, point.Id), stop);
                    await pool.RunAsync();
                    return;
                }

                if (definition.Kind == SceneKind.World && coordinatorRpc != null)
                {
                    point.Coordinator = new WorldEventHandoff(point, definition, coordinatorRpc);
                }
                if (scene.Partitions is { } topology)
                {
                    topology.Changed += change =>
                    {
                        var removed = string.Join(",", change.Removed.Select(block => block.Id));
                        var added = string.Join(",", change.Added.Select(block => block.Id));
                        log.Info(ServerLogEvents.WorldPartitionChanged, host.Role,
                            detail: $"host={host.Name} scene={definition.Name} world={scene.Id} revision={change.Revision} removed={removed} added={added} blocks={topology.Blocks.Count}");
                    };
                }

                await InitializeAsync(point, definition, stop);
                var location = new SceneLocation(scene.Id, point.Id);
                await using var lease = await directory.PublishAsync(definition, location, stop);
                await using var coordinatorLifetime = point.Coordinator;
                if (scene.Partitions != null && worldTransport != null && configuration.Group.GetStartupMinimum(ProcessType.SceneSvr) > 1)
                {
                    point.Hosting = new WorldBlockHosting(point, definition, configuration, worldTransport);
                    using var simulation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var hosting = point.Hosting.RunAsync(simulation.Token);
                    var ticking = point.RunSimulationAsync(definition, entities, simulation.Token);
                    await Task.WhenAny(hosting, ticking);
                    simulation.Cancel();
                    await Task.WhenAll(hosting, ticking);
                }
                else
                {
                    await point.RunSimulationAsync(definition, entities, stop);
                }
            }
            finally
            {
                await points.CloseAsync(scene);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 已接纳的根任务持有清理过程，停机时无需重新入队。
        }
        catch
        {
            // 单个实例启动失败时，收回同一宿主已发布和仍在登记的实例。
            group.Cancel();
            throw;
        }
    }

    private async Task InitializeAsync(SceneSinglePoint point, SceneDefinition definition, CancellationToken stop)
    {
        await point.InitializeResidentsAsync(definition, entities, stop);
        if (point.DockOptions != null)
        {
            await point.OpenDockAsync(checkpoints ?? throw new InvalidOperationException("码头需要世界存档服务。"), definition, stop);
            if (dockPayments != null)
            {
                point.PayDock = dockPayments.SendAsync;
            }
        }
        if (configuration.Encounters.TryGetValue(definition.Name, out var waves))
        {
            if (clears != null)
            {
                point.PublishClear = clears.Enqueue;
            }
            await point.InitializeEncounterAsync(definition, waves, entities, stop);
        }
    }

    private async Task<SceneInstance> OpenAsync(SceneKind kind, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var snapshot = routers.Snapshot;
            if (snapshot.Members.Count == 0)
            {
                await snapshot.Changed.WaitAsync(stop);
                continue;
            }

            try
            {
                return await points.OpenAsync(kind, (id, scene) =>
                    new SceneSinglePoint(id, scene, logic, schema, clock, configuration.Farm, configuration.Dock), stop);
            }
            catch (InvalidOperationException) when (snapshot.Changed.IsCompleted)
            {
                // 从读取快照到实体开始登记期间，最后一个 Router 可能已经离开。
            }
            catch (Exception error) when (error is IOException or TimeoutException ||
                error is RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded })
            {
                await Task.WhenAny(snapshot.Changed, Task.Delay(RegistrationRetry, stop));
            }
        }
    }
}
