using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class PrivateChallengeChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop, bool yard = false)
    {
        var config = TestNodes.LoadConfiguration();
        var ids = services.Ids;
        var clock = new Clock();
        var gameClock = new ServerClock();
        await using var logic = new LogicThread(config);
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
            var entities = new EntityManager(logic, ids, new MemoryEntityRouters(new RouterMember(router, true)));
            var scenes = new SceneInstances(logic, ids, config.SceneSpace);
            var schema = BusinessPropertySchema.Create();
            var points = new SceneSinglePoints(logic, scenes, entities);
            var definition = yard ? config.FarmYard! : config.DefaultDungeon!;
            Task<SceneInstance> Open(SceneKind kind, CancellationToken token) =>
                points.OpenAsync(kind, (id, scene) => new SceneSinglePoint(id, scene, logic, schema, gameClock, config.Farm), token);
            using var closing = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var pool = new PrivateChallenges(definition, Open, points, async (point, dungeon, token) =>
            {
                await point.InitializeResidentsAsync(dungeon, entities, token);
                if (config.Encounters.TryGetValue(dungeon.Name, out var waves))
                {
                    await point.InitializeEncounterAsync(dungeon, waves, entities, token);
                }
            }, entities, clock, services.Log, closing.Token);

            var running = pool.RunAsync();
            var world = await Open(SceneKind.World, stop);
            var entrance = await Open(SceneKind.Dungeon, stop);
            var lobby = (SceneSinglePoint)entrance.Entry!;
            lobby.Challenges = pool;
            try
            {
                var a = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
                var b = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
                a.EnterScene(world);
                b.EnterScene(world);
                if (yard)
                {
                    lobby.Layout = definition;
                    var street = (SceneSinglePoint)world.Entry!;
                    street.Properties.DefinitionName = config.MainScene!.Name;
                    await CheckYardGuestsAsync(a, b, lobby, street, clock, stop);
                    return;
                }
                await a.TransferAsync(lobby, a.Visit.Version, "start-a", stop);
                var first = (SceneSinglePoint)a.Scene!.Entry!;
                try
                {
                    await b.TransferAsync(first, b.Visit.Version, "bypass", stop);
                    throw new Exception("Another player's challenge accepted direct admission.");
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.PermissionDenied)
                {
                }
                await b.TransferAsync(lobby, b.Visit.Version, "start-b", stop);
                var second = (SceneSinglePoint)b.Scene!.Entry!;
                if (first == second || first.Properties.ChallengeOwner != a.BaseId || second.Properties.ChallengeOwner != b.BaseId)
                {
                    throw new Exception("Roles shared a private instance.");
                }

                first.RetainChallenge(a);
                gameClock.ApplyOffset(TimeSpan.FromDays(1));
                if (first.ChallengeExpired())
                {
                    throw new Exception("推进游戏钟提前结束了副本的重连保留期。");
                }
                await entities.DestroyAsync(a.Id, stop);
                var state = new SceneSinglePoint(first.Id, first.Scene, logic, schema);
                state.Properties.RestoreFull(first.Properties.CaptureFull());
                if (state.Properties.ChallengeId != first.Scene.Id ||
                    state.Properties.ChallengeOwner != a.BaseId ||
                    state.Properties.ActiveWave != 1 ||
                    state.Properties.ReconnectUntilUnixMs != clock.Now.AddSeconds(config.SceneSpace.ChallengeRetentionSeconds).ToUnixTimeMilliseconds())
                {
                    throw new Exception("Incomplete challenge snapshot.");
                }
                var originalMembers = first.Scene.SnapshotMembers().Select(member => member.Id).ToArray();
                clock.Now = clock.Now.AddSeconds(config.SceneSpace.ChallengeRetentionSeconds);
                while (scenes.Find(first.Scene.Id) != null)
                {
                    await Task.Delay(10, stop);
                }
                if (entities.Find(first.Id) != null || originalMembers.Any(id => entities.Find(id) != null) ||
                    second.Scene.Entry != second || b.Scene != second.Scene)
                {
                    throw new Exception("Expiry reclaimed incorrect entities.");
                }

                second.HitOwner(100);
                await b.TransferAsync((SceneSinglePoint)world.Entry!, b.Visit.Version, "leave-down", stop);
                if (second.Properties.ChallengeOwner.Length != 0 || ((SceneSinglePoint)world.Entry!).ReadCombat(b) != null)
                {
                    throw new Exception("主动退出后仍持有旧挑战或世界继承了倒地状态。");
                }
                await b.TransferAsync(lobby, b.Visit.Version, "fresh-start", stop);
                var fresh = (SceneSinglePoint)b.Scene!.Entry!;
                var combat = fresh.ReadCombat(b)!;
                if (fresh == second || fresh.Encounter?.Wave != 1 || combat.Down || combat.Hp != combat.MaxHp)
                {
                    throw new Exception("整场重开没有从满生命第一波开始。");
                }

                var guest = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids), stop);
                guest.EnterScene(world);
                var version = guest.Visit.Version;
                try
                {
                    await guest.TransferAsync(lobby, version, "wrong", stop, partyCode: combat.PartyCode + "x");
                    throw new Exception("无效邀请码进入了副本。");
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.PermissionDenied)
                {
                }
                await guest.TransferAsync(lobby, version, "join", stop, partyCode: combat.PartyCode);
                await guest.TransferAsync(lobby, version, "join", stop, partyCode: combat.PartyCode);
                fresh.HitOwner(10);
                if (guest.Scene != fresh.Scene ||
                    fresh.ReadCombat(guest) is not { PartySize: 2, HasPartyCode: false } shared ||
                    shared.Hp != fresh.ReadCombat(b)!.Hp)
                {
                    throw new Exception("队友应共享场景和生命，只有队长能查看邀请。");
                }
                await b.TransferAsync((SceneSinglePoint)world.Entry!, b.Visit.Version, "leader-exit", stop);
                if (fresh.ChallengeExpired() || fresh.ReadCombat(guest) == null)
                {
                    throw new Exception("队长离开不应销毁队友所在的副本。");
                }
                await guest.TransferAsync((SceneSinglePoint)world.Entry!, guest.Visit.Version, "last-exit", stop);
                if (!fresh.ChallengeExpired())
                {
                    throw new Exception("最后一人主动离开后应关闭挑战。");
                }
            }
            finally
            {
                closing.Cancel();
                try
                {
                    await running;
                }
                catch (OperationCanceledException) when (closing.IsCancellationRequested)
                {
                }
                await points.CloseAsync(entrance);
                await points.CloseAsync(world);
            }
        }, stop);
    }

    private static async Task CheckYardGuestsAsync(PlayerSoul owner, PlayerSoul guest, SceneSinglePoint lobby,
        SceneSinglePoint world, Clock clock, CancellationToken stop)
    {
        var door = world.FarmDoor!.Value;
        await owner.Visit.ReportPositionAsync(owner.Visit.Version, _ => Task.FromResult((door.X, door.Y)), stop);
        await owner.TransferAsync(lobby, owner.Visit.Version, "enter-owner", stop);
        var version = guest.Visit.Version;
        await MongoArchiveChecks.ExpectErrorAsync(() =>
            guest.TransferAsync(lobby, version, "unconfirmed", stop, owner.BaseId, yardReceiptOnly: true), StatusCode.PermissionDenied);

        var entered = await guest.TransferAsync(lobby, version, "visit", stop, owner.BaseId);
        var confirmed = await guest.TransferAsync(lobby, version, "visit", stop, owner.BaseId, yardReceiptOnly: true);
        var room = (SceneSinglePoint)owner.Scene!.Entry!;
        if (entered != confirmed || owner.Scene != guest.Scene || !room.Scene.VisibleTo(owner.Id).Contains(guest))
        {
            throw new Exception("同院访客应在主人的 AOI 内，已接纳的拜访在好友关系撤销后仍可确认原回执。");
        }

        await owner.TransferAsync(world, owner.Visit.Version, "owner-goes-home", stop);
        clock.Now = clock.Now.AddSeconds(room.Scene.Space.ChallengeRetentionSeconds + 1);
        if (room.ChallengeExpired() || guest.Scene != room.Scene)
        {
            throw new Exception("主人离院后仍有访客，不能回收场景。");
        }
        await guest.TransferAsync(world, guest.Visit.Version, "guest-goes-home", stop);
        clock.Now = clock.Now.AddSeconds(room.Scene.Space.ChallengeRetentionSeconds + 1);
        if (!room.ChallengeExpired())
        {
            throw new Exception("最后一人离院后应开始回收倒计时。");
        }
    }
}
