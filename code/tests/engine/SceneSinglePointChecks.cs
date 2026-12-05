using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class SceneSinglePointChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();
        await logic.InvokeAsync(() => CheckScenesAsync(services, logic, deadline.Token), deadline.Token);
    }

    private static async Task CheckScenesAsync(TestServices services, LogicThread logic, CancellationToken stop)
    {
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var entities = new EntityManager(logic, services.Ids, routers);
        var scenes = new SceneInstances(logic, services.Ids);
        var points = new SceneSinglePoints(logic, scenes, entities);
        var schema = BusinessPropertySchema.Create();
        var methods = new EntityMethods();
        SceneProtocol.Bind(methods);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);

        SceneSinglePoint Create(string id, SceneInstance scene) => new(id, scene, logic, schema);
        Task<SceneEventResult> CallAsync(string id, bool trigger) =>
            calls.CallAsync<SceneEventResult>(id, new SceneEventRequest { Trigger = trigger }, stop);

        var world = await points.OpenAsync(SceneKind.World, Create, stop);
        var worldPoint = world.Entry as SceneSinglePoint ?? throw new Exception("主场景缺少业务单点。");
        var registering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        routers.BeforeRegister = (_, token) =>
        {
            registering.TrySetResult();
            return confirm.Task.WaitAsync(token);
        };

        SceneInstance? pendingScene = null;
        SceneSinglePoint? pendingPoint = null;
        var opening = points.OpenAsync(SceneKind.Dungeon, (id, scene) =>
        {
            pendingScene = scene;
            pendingPoint = Create(id, scene);
            return pendingPoint;
        }, stop);
        try
        {
            await registering.Task.WaitAsync(stop);
            if (pendingScene is null || pendingPoint is null)
            {
                throw new Exception("登记开始时尚未创建副本场景单点。");
            }

            if (opening.IsCompleted || pendingScene.Entry is not null || entities.Find(pendingPoint.Id) is not null)
            {
                throw new Exception("Router 确认登记前已发布副本场景单点。");
            }

            await ExpectUnavailableAsync(() => CallAsync(pendingPoint.Id, true));
        }
        finally
        {
            confirm.TrySetResult();
        }

        var dungeon = await opening.WaitAsync(stop);
        var dungeonPoint = dungeon.Entry as SceneSinglePoint ?? throw new Exception("副本场景缺少业务单点。");
        if (dungeon != pendingScene || dungeonPoint != pendingPoint || dungeonPoint.Id == worldPoint.Id)
        {
            throw new Exception("登记完成后未发布该副本独立的场景单点。");
        }

        var before = await CallAsync(dungeonPoint.Id, false);
        var triggered = await CallAsync(dungeonPoint.Id, true);
        var after = await CallAsync(dungeonPoint.Id, false);
        var worldState = await CallAsync(worldPoint.Id, false);
        if (before.Triggered ||
            !triggered.Triggered ||
            !after.Triggered ||
            !dungeonPoint.Properties.EventTriggered ||
            worldState.Triggered ||
            worldPoint.Properties.EventTriggered)
        {
            throw new Exception("副本事件的 RPC 回执、单点属性或主场景隔离错误。");
        }

        await points.CloseAsync(dungeon);
        await ExpectUnavailableAsync(() => CallAsync(dungeonPoint.Id, true));
        if (dungeon.Entry is not null ||
            scenes.Find(dungeon.Id) is not null ||
            routers.Contains(router, dungeonPoint.Id) ||
            scenes.Find(world.Id) != world ||
            world.Entry != worldPoint ||
            !routers.Contains(router, worldPoint.Id))
        {
            throw new Exception("关闭副本后，场景入口或 Router 登记未按实例隔离。");
        }

        var surviving = await CallAsync(worldPoint.Id, true);
        if (!surviving.Triggered || !worldPoint.Properties.EventTriggered)
        {
            throw new Exception("关闭副本后，主场景单点未能继续处理事件。");
        }

        await points.CloseAsync(world);
    }

    private static async Task ExpectUnavailableAsync(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
        {
            return;
        }

        throw new Exception("向未登记或已关闭的场景单点发送 RPC 应返回 Unavailable。");
    }
}
