using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Business.Properties;
using TGame.Server.Logic.Properties;
using TGame.Transport;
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

            if (mode == "--aoi-transfer")
            {
                await Position(third, 0, 0);
                var oldVersion = third.Visit.Version;
                var pending = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
                var late = third.Visit.ReportPositionAsync(oldVersion, _ => pending.Task);
                Task<SceneVisitResult> Transfer(SceneInstance target) =>
                    third.Visit.TransitionAsync(third.Visit.Version, ids.GenId(), target.Id,
                        _ => Task.FromResult((target.Id, target.Entry!.Id)), () => third.MoveTo(target));

                var inDungeon = await Transfer(dungeon);
                if (dungeon.VisibleTo(second.Id).Single() != third || world.VisibleTo(first.Id).Count != 0)
                {
                    throw new Exception("Transfer must replace old edges when the new version commits.");
                }

                var back = await Transfer(world);
                pending.SetResult((radius + 1, 0));
                if (await late ||
                    third.TryLeaveScene(world.Id, oldVersion) ||
                    third.TryLeaveScene(dungeon.Id, inDungeon.Version) ||
                    world.VisibleTo(first.Id).Single() != third ||
                    dungeon.VisibleTo(second.Id).Count != 0 ||
                    !third.TryLeaveScene(world.Id, back.Version) ||
                    world.VisibleTo(first.Id).Count != 0)
                {
                    throw new Exception("Only the current visit may change or release the rebuilt view.");
                }
            }

            if (mode == "--aoi-subscribe")
            {
                var methods = new PeerRpcMethods();
                new SceneViewService(logic, entities, TimeProvider.System).Bind(methods);
                var request = new GetSceneView { SoulId = first.Id, SceneId = world.Id, Version = first.Visit.Version };
                var initial = await CallAsync(methods, request);
                if (!initial.Reset || initial.Entities.Single().Id != first.Id)
                {
                    throw new Exception("The initial snapshot and its cursor must agree.");
                }

                var root = new BaseAttributesState(logic, schema)
                {
                    Score = 91,
                    Title = "hidden",
                    Scratch = new AttributeDetailsState(logic, schema) { Rank = 8 },
                    Details = new AttributeDetailsState(logic, schema) { Label = "public" }
                };
                var npc = await entities.CreateAsync(id => new Actor(id, root));
                npc.MoveTo(world);
                await Position(third, 0, 0);
                await Position(third, radius + 1, 0);
                request.AfterRevision = initial.Revision;
                var resumed = await CallAsync(methods, request);
                var actor = resumed.Entities.Single(item => item.Id == npc.Id);
                var owner = SceneViewService.Capture(npc, true);
                if (resumed.Reset ||
                    !resumed.Equals(await CallAsync(methods, request)) ||
                    !resumed.Changes.Select(edge => (edge.ActorId, edge.Entered)).SequenceEqual(
                        [(npc.Id, true), (third.Id, true), (third.Id, false)]) ||
                    actor.Properties.Keys.Single() != BaseAttributes.DetailsFieldNumber ||
                    !owner.Properties.ContainsKey(BaseAttributes.ScoreFieldNumber) ||
                    !owner.Properties.ContainsKey(BaseAttributes.ScratchFieldNumber) ||
                    owner.Properties.ContainsKey(BaseAttributes.TitleFieldNumber))
                {
                    throw new Exception("Reconnect must replay edges and respect owner/public property visibility.");
                }

                request.AfterRevision = resumed.Revision;
                request.AfterFrame = 0;
                var baseline = await CallAsync(methods, request);
                request.AfterFrame = baseline.Frame;
                root.Score++;
                var idle = await CallAsync(methods, request);
                if (baseline.Frame == 0 || idle.BaseFrame != baseline.Frame || idle.Entities.Count != 0)
                {
                    throw new Exception("静止帧和他人的私有属性变化不应传送实体。");
                }

                request.AfterFrame = idle.Frame;
                root.Details!.Label = "changed";
                var changed = await CallAsync(methods, request);
                if (changed.Entities.Single().Id != npc.Id || changed.Entities[0].Properties.Keys.Single() != BaseAttributes.DetailsFieldNumber)
                {
                    throw new Exception("公开属性改变时应只传送对应实体。");
                }

                request.AfterFrame = changed.Frame;
                await entities.DestroyAsync(npc.Id);
                var left = await CallAsync(methods, request);
                var recovered = await CallAsync(methods, request);
                if (left.Removed.Single() != npc.Id || recovered.BaseFrame != 0 || recovered.Entities.Single().Id != first.Id)
                {
                    throw new Exception("离场必须移除实体，缺帧必须恢复完整视野。");
                }

                var rejected = await DispatchAsync(methods, request, ProcessType.BaseSvr);
                request.Version = second.Visit.Version;
                var stale = await DispatchAsync(methods, request, ProcessType.GateSvr);
                if (rejected.Error?.StatusCode != (int)StatusCode.PermissionDenied ||
                    stale.Error?.StatusCode != (int)StatusCode.FailedPrecondition)
                {
                    throw new Exception("Scene RPC accepted the wrong peer or visit.");
                }
            }

            if (mode == "--scene-move")
            {
                var clock = new MovementClock();
                var methods = new PeerRpcMethods();
                new SceneViewService(logic, entities, clock).Bind(methods);
                await Position(third, 0, 0);
                var request = new MoveScenePlayer
                {
                    SoulId = first.Id, SceneId = world.Id, Version = first.Visit.Version,
                    Sequence = 1, Dx = 1
                };
                var step = world.Space.StepSize;
                var observer = new GetSceneView { SoulId = third.Id, SceneId = world.Id, Version = third.Visit.Version };
                var moved = await CallAsync(methods, request);
                var seen = await CallAsync(methods, observer);
                if (moved.Entities.Single(item => item.Id == first.Id).X != step ||
                    seen.Entities.Single(item => item.Id == first.Id).X != step ||
                    moved.Entities.Single(item => item.Id == third.Id).X != 0)
                {
                    throw new Exception("Both players must receive the authoritative first step.");
                }

                request.Sequence = 2;
                var throttled = await CallAsync(methods, request);
                clock.Advance(world.Space.MoveIntervalMilliseconds);
                var replay = await CallAsync(methods, request);
                request.Sequence = 1;
                var late = await CallAsync(methods, request);
                if (first.X != step || throttled.LastSequence != 2 || !throttled.Equals(replay) || !replay.Equals(late))
                {
                    throw new Exception("Throttled, duplicate or out-of-order input moved the player.");
                }

                request.Sequence = 3;
                request.Dy = 1;
                var diagonal = await DispatchAsync(methods, request, ProcessType.GateSvr);
                request.Dx = int.MinValue;
                var excessive = await DispatchAsync(methods, request, ProcessType.GateSvr);
                if (diagonal.Error?.StatusCode != (int)StatusCode.InvalidArgument ||
                    excessive.Error?.StatusCode != (int)StatusCode.InvalidArgument ||
                    first.Visit.LastSequence != 2)
                {
                    throw new Exception("Invalid directions must be rejected before consuming sequence.");
                }

                request.Dx = 0;
                await Position(first, world.Space.HalfExtent, world.Space.HalfExtent);
                var edge = await CallAsync(methods, request);
                if (first.Y != world.Space.HalfExtent || edge.LastSequence != 3)
                {
                    throw new Exception("Movement exceeded the inclusive world bounds.");
                }

                await first.Visit.TransitionAsync(first.Visit.Version, ids.GenId(), dungeon.Id,
                    _ => Task.FromResult((dungeon.Id, dungeon.Entry!.Id)), () => first.MoveTo(dungeon));
                var stale = await DispatchAsync(methods, request, ProcessType.GateSvr);
                request.Version = first.Visit.Version;
                request.SceneId = dungeon.Id;
                request.Sequence = 1;
                request.Dy = -1;
                var entered = await CallAsync(methods, request);
                if (stale.Error?.StatusCode != (int)StatusCode.FailedPrecondition ||
                    entered.LastSequence != 1 ||
                    (first.X, first.Y) != (0, -step))
                {
                    throw new Exception("A new visit must reset movement and reject late input from the previous visit.");
                }
            }

            await points.CloseAsync(world);
            await points.CloseAsync(dungeon);
        });
    }

    private sealed class MovementClock : TimeProvider
    {
        private long milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
        public void Advance(int elapsed) => milliseconds += elapsed;
    }

    private sealed class Actor(string id, PropertyNode properties) : SceneMember(id), ISceneVisible, ISceneVisibleProperties
    {
        public string Kind => "NPC";
        public string Name => "Guide";
        public int X => 0;
        public int Y => 0;
        public PropertyNode Properties => properties;
    }

    private static Task<RpcReply> DispatchAsync(PeerRpcMethods methods, IMessage message, ProcessType type)
    {
        var peer = new PeerIdentity(new ServerProcess(type, 1).Name, 1);
        var request = new RpcRequest { RequestId = Guid.NewGuid().ToString("N"), Payload = Any.Pack(message) };
        return methods.DispatchAsync(peer, request, CancellationToken.None);
    }

    private static async Task<SceneView> CallAsync(PeerRpcMethods methods, IMessage message)
    {
        var reply = await DispatchAsync(methods, message, ProcessType.GateSvr);
        return PeerLink.ReadReply<SceneView>(reply);
    }

    private static Task<bool> Position(PlayerSoul soul, int x, int y) =>
        soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((x, y)));
}
