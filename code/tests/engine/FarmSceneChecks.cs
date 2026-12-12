using Google.Protobuf;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class FarmSceneChecks
{
    private sealed class CalendarClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class BaseRoute(string owner) : IEntityCalls
    {
        internal int Calls;
        internal string? ReplyOwner;
        internal Action? BeforeReply;

        public Task<T> CallAsync<T>(string entityId, IMessage request, CancellationToken stop = default)
            where T : IMessage<T>, new()
        {
            if (entityId != owner || request is not ApplyFarmCommand command || command.BaseId != owner)
            {
                throw new Exception("菜圃命令发给了错误角色。");
            }
            Calls++;
            BeforeReply?.Invoke();
            return Task.FromResult((T)(IMessage)new FarmResult { BaseId = ReplyOwner ?? owner, Revision = 3 });
        }
        public Task NotifyAsync(string entityId, IMessage notice, CancellationToken stop = default) => throw new NotSupportedException();
    }

    internal static async Task RunAsync(CancellationToken stop)
    {
        await using var services = new TestServices();
        await services.Ids.InitializeAsync(stop);
        var config = TestNodes.LoadConfiguration();
        var farm = config.Farm ?? throw new Exception("缺少示例菜圃。");
        await using var logic = new LogicThread(config);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var gate = new PeerIdentity(new ServerProcess(ProcessType.GateSvr, 1).Name, 1);
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
            var scenes = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
            var clock = new CalendarClock();
            SceneSinglePoint Point(string id, SceneInstance instance) => new(id, instance, logic, BusinessPropertySchema.Create(), clock, farm);
            var world = await scenes.OpenAsync(SceneKind.World, Point, stop);
            var dungeon = await scenes.OpenAsync(SceneKind.Dungeon, Point, stop);
            var point = (SceneSinglePoint)world.Entry!;
            point.Properties.DefinitionName = farm.Scene;
            var baseId = services.Ids.GenId();
            var player = await entities.CreateAsync(id => new PlayerSoul(id, baseId, logic, services.Ids), stop);
            var session = Guid.NewGuid().ToString("N");
            var control = new PlayerControl { SoulId = player.Id, PlayerId = baseId, SessionId = session };
            string controller = PlayerControlIdentity.ControllerId(gate, control);
            player.EnterScene(world, controller);
            var command = new UseSceneFarm { Control = control, SceneId = world.Id, Version = player.Visit.Version,
                Command = new FarmCommand { Operation = FarmOperation.Read } };
            var methods = new PeerRpcMethods();
            var routes = new BaseRoute(baseId);
            new SceneInteractions(logic, entities, routes, config).Bind(methods);
            new SceneViewService(logic, entities, clock).Bind(methods);
            var sunny = await CombatChecks.View(methods, player);
            clock.Now = clock.Now.AddSeconds(2L * farm.DaySeconds);
            var rainy = await CombatChecks.View(methods, player);
            if (!sunny.HasRaining ||
                sunny.Raining ||
                !rainy.HasRaining ||
                !rainy.Raining)
            {
                throw new Exception("露天主场景的快照应随服务器换日从晴转雨。");
            }
            Task<FarmResult> Call() => CombatChecks.Call<FarmResult>(methods, command);
            async Task Reject(StatusCode code)
            {
                try { await Call(); }
                catch (RpcException error) when (error.StatusCode == code) { return; }
                throw new Exception($"菜圃请求应拒绝为 {code}。");
            }

            try
            {
                var radius = config.SceneSpace.InteractionRadius;
                await player.Visit.ReportPositionAsync(command.Version, _ => Task.FromResult((farm.Point.X + radius, farm.Point.Y + 1)));
                await Reject(StatusCode.OutOfRange);
                command.Command = new FarmCommand { Operation = FarmOperation.Claim, RequestId = "claim" };
                await Reject(StatusCode.OutOfRange);
                command.Command = new FarmCommand { Operation = FarmOperation.JarCollect, RequestId = "jar", ExpectedRevision = 3 };
                await Reject(StatusCode.OutOfRange);
                await player.Visit.ReportPositionAsync(command.Version, _ => Task.FromResult((farm.Point.X + radius, farm.Point.Y)));
                control.PlayerId = services.Ids.GenId();
                await Reject(StatusCode.PermissionDenied);
                control.PlayerId = baseId;
                control.SessionId = Guid.NewGuid().ToString("N");
                await Reject(StatusCode.PermissionDenied);
                control.SessionId = session;
                command.Version = services.Ids.GenId();
                await Reject(StatusCode.FailedPrecondition);
                command.Version = player.Visit.Version;
                point.Properties.DefinitionName = "another-world";
                await Reject(StatusCode.FailedPrecondition);
                point.Properties.DefinitionName = farm.Scene;
                if (routes.Calls != 0)
                {
                    throw new Exception("拒绝的访问触发了 Base 调用。");
                }
                // Gate 给出的截止时间必须穿过场景逻辑队列，继续约束发往 Base 的调用。
                var request = RpcFrames.Request(command, services.Ids.GenId()).Request;
                request.DeadlineUnixMs = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
                long forwarded = 0;
                routes.BeforeReply = () => forwarded = PeerRpcMethods.CurrentDeadline.Value;
                var receipt = PeerLink.ReadReply<FarmResult>(await methods.DispatchAsync(gate, request, stop));
                routes.BeforeReply = null;
                if (forwarded != request.DeadlineUnixMs)
                {
                    throw new Exception($"场景转发丢失了上游截止时间，期望 {request.DeadlineUnixMs}，实际 {forwarded}。");
                }
                if (receipt.SceneId != world.Id || receipt.Version != command.Version || receipt.BaseId != baseId || routes.Calls != 1)
                {
                    throw new Exception("边界格的合法访问缺少本人入场回执。");
                }
                routes.ReplyOwner = services.Ids.GenId();
                await Reject(StatusCode.DataLoss);
                routes.ReplyOwner = null;
                routes.BeforeReply = () =>
                {
                    player.TryLeaveScene(world.Id, command.Version);
                    player.EnterScene(dungeon, controller);
                };
                await Reject(StatusCode.FailedPrecondition);
                routes.BeforeReply = null;
                command.SceneId = dungeon.Id;
                command.Version = player.Visit.Version;
                ((SceneSinglePoint)dungeon.Entry!).Properties.DefinitionName = farm.Scene;
                if ((await CombatChecks.View(methods, player)).HasRaining)
                {
                    throw new Exception("进入副本后仍收到露天的天气。");
                }
                await Reject(StatusCode.FailedPrecondition);
                if (routes.Calls != 3)
                {
                    throw new Exception("非农田副本访问触发了 Base 调用。");
                }
            }
            finally
            {
                await scenes.CloseAsync(dungeon);
                await scenes.CloseAsync(world);
            }
        }, stop);
    }
}
