using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Transport;

internal static partial class DockBoardChecks
{
    private sealed record Role(PlayerControl Control, PlayerSoul Soul)
    {
        internal UseSceneDock Use(string request = "", string item = "", int quantity = 0) => new()
        {
            Control = Control, SceneId = Soul.Scene!.Id, Version = Soul.Visit.Version,
            Command = new DockCommand { RequestId = request, ItemId = item, Quantity = quantity }
        };
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition)
        {
            throw new Exception(detail);
        }
    }

    private static async Task Reject(StatusCode code, Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (RpcException ex) when (ex.StatusCode == code)
        {
            return;
        }
        throw new Exception($"码头请求应拒绝为 {code}。");
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var marker = SceneView.Descriptor.FindFieldByNumber(24);
        if (marker?.Name != "dock_board" || marker.MessageType.FindFieldByName("revision")?.FieldType != FieldType.Int64)
        {
            throw new Exception("场景视图 24 号字段应提供带已交件数版本的码头收集板标记。");
        }
        var config = TestNodes.LoadConfiguration();
        var dock = config.Dock ?? throw new Exception("正式配置缺少码头。");
        Check(ConfiguredSceneChecks.CreateConfiguration(ServerProcess.Parse(config.Scenes[dock.Scene].Host)).Dock == null,
            "旧场景配置应可省略码头。");
        var directory = new ConfiguredSceneChecks.MemoryDirectory();
        var router = services.CreateNode(new ServerProcess(ProcessType.RouterSvr, 1), config);
        var host = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        var anchor = services.CreateNode(ServerProcess.Parse(config.Scenes[dock.Scene].Host), config);
        var gate = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.GateSvr), 1), 1);
        await using var logic = new LogicThread(config);
        logic.Start();
        var schema = BusinessPropertySchema.Create();
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(new(router.Name, 1), true)));
        var scenes = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName,
            new MemoryArchiveCommands().ExecuteAsync);
        var players = new PlayerService(logic, entities, schema, new EntityPersistence(logic, services.Ids, store), services.Ids);
        var methods = new EntityMethods();
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var souls = new PlayerSouls(logic, entities, calls, services.Ids);
        players.BindGate(host, calls, calls, config, directory, methods);
        new SceneAdmissionService(logic, entities, souls).Bind(methods);
        players.BindDockPayments(host, dock);
        new DockPayments(router, config, directory).BindRouter();
        var payments = new DockPayments(anchor, config, directory);
        new SceneInteractions(logic, entities, calls, config).Bind(anchor.Methods);
        new SceneViewService(logic, entities, TimeProvider.System).Bind(anchor.Methods);

        int lost = 0;
        Frame LoseFirstAck(Frame frame)
        {
            var payload = frame.Reply?.Payload;
            if (payload?.Is(DockDebitReceipt.Descriptor) == true &&
                payload.Unpack<DockDebitReceipt>().Debit.Command.RequestId == "first" && Interlocked.Exchange(ref lost, 1) == 0)
            {
                return new Frame { Reply = new RpcReply { RequestId = frame.Reply!.RequestId,
                    Error = new RpcError { StatusCode = (int)StatusCode.DeadlineExceeded, Detail = "模拟落账后丢回执" } } };
            }
            return frame;
        }
        await using var sceneLink = new MemoryPeerConnection(anchor, 2, router, 1, services.Ids.GenId(), stop, LoseFirstAck);
        await using var baseLink = new MemoryPeerConnection(host, 3, router, 1, services.Ids.GenId(), stop);
        while (anchor.ConnectedPeers(ProcessType.RouterSvr).Length == 0 || router.ConnectedPeers(ProcessType.BaseSvr).Length == 0)
        {
            await Task.Delay(5, stop);
        }

        await logic.InvokeAsync(async () =>
        {
            SceneSinglePoint Point(string id, SceneInstance s) => new(id, s, logic, schema, dock: dock) { PayDock = payments.SendAsync };
            var world = await scenes.OpenAsync(SceneKind.World, Point, stop);
            var point = (SceneSinglePoint)world.Entry!;
            point.Properties.DefinitionName = dock.Scene;
            await point.OpenDockAsync(directory.Checkpoints, config.Scenes[dock.Scene], stop);
            await using var listing = await directory.PublishAsync(config.Scenes[dock.Scene], new SceneLocation(world.Id, point.Id), stop);
            Task<DockResult> Call(UseSceneDock request) => CombatChecks.Call<DockResult>(anchor.Methods, request);

            async Task<Role> Arrive(params (string Item, int Count)[] bag)
            {
                var p = await players.CreateAsync(stop);
                foreach (var (item, count) in bag)
                {
                    await p.ApplyMarketAsync(new MarketAsset { Owner = p.Id, Receipt = item, Item = item, Delta = count }, stop);
                }
                var control = new PlayerControl { PlayerId = p.Id, SoulId = p.SoulId, SessionId = Guid.NewGuid().ToString("N") };
                return await Enter(control);
            }
            async Task<Role> Enter(PlayerControl control)
            {
                await CombatChecks.Call<Empty>(host.Methods, new ClaimGatePlayer { Control = control });
                var controller = PlayerControlIdentity.ControllerId(gate, control);
                var soul = await souls.BindAsync(control.PlayerId, control.SoulId, stop, controller);
                Check(soul.BaseHost == host.Name, "受控角色绑定未携带实际 Base 宿主。");
                soul.EnterScene(world, controller);
                await soul.Visit.ReportPositionAsync(soul.Visit.Version, _ => Task.FromResult((dock.Board.X, dock.Board.Y)));
                return new Role(control, soul);
            }
            async Task<long> Balance(Role role, string item)
            {
                var p = await players.OpenAssignedAsync(role.Control.PlayerId, false, stop);
                var inventory = await p.ReadInventoryAsync(p.Id, config, stop);
                return inventory.Items.FirstOrDefault(stack => stack.ItemId == item)?.Quantity ?? 0;
            }

            try
            {
                var alice = await Arrive(("wood", 1), ("river_perch", 1));
                var bob = await Arrive(("wood", 1), ("river_perch", 1), ("pickled_radish", 1));
                var initial = await Call(bob.Use());
                var needs = initial.Materials.ToDictionary(m => m.ItemId, m => m.Required);
                Check(initial.BaseId == bob.Control.PlayerId && initial.SceneId == world.Id && initial.Version == bob.Soul.Visit.Version &&
                    initial.Stage == DockStage.Ruined && initial.Revision == 0 && initial.Materials.Count == 3 &&
                    initial.Materials.All(m => m.Delivered == 0 && m.Name == config.Items[m.ItemId]) &&
                    needs["wood"] == 2 && needs["pickled_radish"] == 1 && needs["river_perch"] == 1, "初始板面或正式需求错误。");
                var view = await CombatChecks.View(anchor.Methods, bob.Soul);
                Check(view.DockBoard is { X: 4, Y: 6, Stage: DockStage.Ruined, Revision: 0 }, "入场首帧缺少正式码头坐标。");
                await Reject(StatusCode.PermissionDenied, () => CombatChecks.Call<DockResult>(anchor.Methods, bob.Use(), ProcessType.RouterSvr));
                var stolen = bob.Use("bad", "wood", 1);
                stolen.Control = alice.Control.Clone();
                stolen.Control.SessionId = bob.Control.SessionId;
                await Reject(StatusCode.PermissionDenied, () => Call(stolen));
                var stale = bob.Use();
                stale.Version = services.Ids.GenId();
                await Reject(StatusCode.FailedPrecondition, () => Call(stale));
                await bob.Soul.Visit.ReportPositionAsync(bob.Soul.Visit.Version, _ => Task.FromResult((0, 0)));
                await Reject(StatusCode.OutOfRange, () => Call(bob.Use()));
                await Reject(StatusCode.OutOfRange, () => Call(bob.Use("far", "wood", 1)));
                await bob.Soul.Visit.ReportPositionAsync(bob.Soul.Visit.Version, _ => Task.FromResult((dock.Board.X, dock.Board.Y)));
                await Reject(StatusCode.InvalidArgument, () => Call(bob.Use("partial")));
                await Reject(StatusCode.InvalidArgument, () => Call(bob.Use("bad", "grass", 1)));
                await Reject(StatusCode.FailedPrecondition, () => Call(bob.Use("extra", "wood", 3)));

                var first = alice.Use("first", "wood", 1);
                directory.Checkpoints.LoseNextAck = true;
                await Reject(StatusCode.Unavailable, () => Call(first));
                Check(await Balance(alice, "wood") == 1, "预留还未确认就发起了 Base 扣包。");
                await Reject(StatusCode.DeadlineExceeded, () => Call(first));
                Check((await Call(bob.Use())).Revision == 0 && await Balance(alice, "wood") == 0, "回执丢失时提前公布了物资。");
                var paid = await Call(first);
                Check(paid.RequestId == "first" && paid.Revision == 1 && paid.Stage == DockStage.Ruined &&
                    (await Call(first)).Equals(paid), "原木分次交付或重放错误。");
                Check((await CombatChecks.View(anchor.Methods, bob.Soul, view.Revision)).DockBoard.Revision == 1,
                    "阶段未变时另一角色的增量场景视图未带新版本。");
                await Reject(StatusCode.AlreadyExists, () => Call(alice.Use("first", "river_perch", 1)));
                Check((await Call(bob.Use("first", "wood", 1))).Stage == DockStage.Frame, "不同角色应可用各自的请求号补齐木架。");
                await Reject(StatusCode.FailedPrecondition, () => Call(alice.Use("short", "pickled_radish", 1)));
                await Reject(StatusCode.AlreadyExists, () => Call(alice.Use("short", "river_perch", 1)));
                point.PayDock = async (debit, token) =>
                {
                    var ack = await payments.SendAsync(debit, token);
                    directory.Checkpoints.LoseNextAck = true;
                    return ack;
                };
                await Reject(StatusCode.Unavailable, () => Call(bob.Use("pickle", "pickled_radish", 1)));
                point.PayDock = payments.SendAsync;
                Check((await Call(bob.Use())).Revision == 2 && await Balance(bob, "pickled_radish") == 0,
                    "确认存档回包未知时公开了未经核实的新版本。");
                Check((await Call(bob.Use("pickle", "pickled_radish", 1))) is { Stage: DockStage.Frame, Revision: 3 },
                    "明确拒付后没有释放预留或没有更新板面版本。");

                var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                point.PayDock = async (debit, token) =>
                {
                    var ack = await payments.SendAsync(debit, token);
                    arrived.SetResult();
                    await release.Task.WaitAsync(token);
                    return ack;
                };
                var last = Call(alice.Use("fish", "river_perch", 1));
                await arrived.Task.WaitAsync(stop);
                try
                {
                    await Reject(StatusCode.Unavailable, () => Call(bob.Use("race", "river_perch", 1)));
                    Check(await Balance(bob, "river_perch") == 1, "争抢最后一件时多扣了另一名角色。");
                    var successor = Point(point.Id, world);
                    successor.Properties.RestoreFull(point.Properties.CaptureFull());
                    world.Entry = successor;
                    await successor.OpenDockAsync(directory.Checkpoints, config.Scenes[dock.Scene], stop);
                    await CombatChecks.Call<Empty>(host.Methods, new ReleaseGatePlayer { Control = alice.Control, MayHaveEntered = true });
                    Check(entities.Find(alice.Control.PlayerId) == null, "离线恢复前角色仍在 Base 驻留。");
                    await successor.RecoverDockAsync(stop);
                    var open = await Call(bob.Use());
                    Check(open.Stage == DockStage.Open && open.Revision == 4 && open.Materials.All(m => m.Required == m.Delivered),
                        "快照恢复后未按离线角色的原扣款回执开放码头。");
                    Check(entities.Find(alice.Control.PlayerId) == null && await Balance(alice, "river_perch") == 0,
                        "离线重取回执改变了扣款或角色驻留。");
                    await Reject(StatusCode.FailedPrecondition, () => Call(bob.Use("race", "river_perch", 1)));
                    var oldVisit = bob.Use();
                    await CombatChecks.Call<Empty>(host.Methods, new ReleaseGatePlayer { Control = bob.Control, MayHaveEntered = true });
                    Check(entities.Find(bob.Control.PlayerId) == null && entities.Find(bob.Control.SoulId) == null,
                        "断线释放后角色或受控 Soul 仍驻留。");
                    var newSession = bob.Control.Clone();
                    newSession.SessionId = Guid.NewGuid().ToString("N");
                    bob = await Enter(newSession);
                    await Reject(StatusCode.PermissionDenied, () => Call(oldVisit));
                    oldVisit.Control = newSession;
                    await Reject(StatusCode.FailedPrecondition, () => Call(oldVisit));
                    Check((await Call(bob.Use("pickle", "pickled_radish", 1))).Revision == 4 &&
                        (await CombatChecks.View(anchor.Methods, bob.Soul)).DockBoard.Stage == DockStage.Open, "重进丢失公共进度。");
                }
                finally
                {
                    release.TrySetResult();
                }
                await Reject(StatusCode.FailedPrecondition, () => last);
                point.Properties.DefinitionName = "other-world";
                world.Entry = point;
                Check((await CombatChecks.View(anchor.Methods, bob.Soul)).DockBoard == null, "错误世界显示了码头。");
                await Reject(StatusCode.FailedPrecondition, () => Call(bob.Use()));

                // 同一逻辑世界更换运行时入口后仍用原板和原扣款回执。
                await listing.DisposeAsync();
                var fresh = await scenes.OpenAsync(SceneKind.World, Point, stop);
                try
                {
                    var newPoint = (SceneSinglePoint)fresh.Entry!;
                    newPoint.Properties.DefinitionName = dock.Scene;
                    await newPoint.OpenDockAsync(directory.Checkpoints, config.Scenes[dock.Scene], stop);
                    await using var newListing = await directory.PublishAsync(config.Scenes[dock.Scene], new(fresh.Id, newPoint.Id), stop);
                    bob.Soul.TryLeaveScene(world.Id, bob.Soul.Visit.Version);
                    bob.Soul.EnterScene(fresh, PlayerControlIdentity.ControllerId(gate, bob.Control));
                    await bob.Soul.Visit.ReportPositionAsync(bob.Soul.Visit.Version, _ => Task.FromResult((dock.Board.X, dock.Board.Y)));
                    var restored = await players.OpenAssignedAsync(bob.Control.PlayerId, false, stop);
                    await restored.ApplyMarketAsync(new MarketAsset
                    {
                        Owner = restored.Id, Receipt = "restock", Item = "wood", Delta = 2
                    }, stop);
                    var replay = await Call(bob.Use("first", "wood", 1));
                    Check(replay is { Stage: DockStage.Open, Revision: 4 } && await Balance(bob, "wood") == 2,
                        "重建入口丢失开放状态或从新库存再次扣包。");
                    await Reject(StatusCode.FailedPrecondition, () => Call(bob.Use("new", "wood", 2)));
                }
                finally
                {
                    await scenes.CloseAsync(fresh);
                }
                var other = config.Scenes[dock.Scene] with { Name = "OtherDockWorld" };
                var separate = await scenes.OpenAsync(SceneKind.World, (id, s) =>
                    new SceneSinglePoint(id, s, logic, schema, dock: dock with { Scene = other.Name }), stop);
                try
                {
                    var peer = (SceneSinglePoint)separate.Entry!;
                    peer.Properties.DefinitionName = other.Name;
                    await peer.OpenDockAsync(directory.Checkpoints, other, stop);
                    Check(peer.Properties.DockBoard!.BoardId == separate.Id && peer.DockRevision == 0,
                        "同一运行组的两个逻辑世界共用了收集板。");
                }
                finally
                {
                    await scenes.CloseAsync(separate);
                }
            }
            finally
            {
                world.Entry = point;
                await scenes.CloseAsync(world);
            }
        }, stop);
    }
}
