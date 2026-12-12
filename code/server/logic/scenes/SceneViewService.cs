using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public interface ISceneVisibleProperties
{
    PropertyNode Properties { get; }
}

public sealed partial class SceneViewService(LogicThread logic, EntityManager entities, TimeProvider clock)
{
    public void Bind(PeerRpcMethods methods)
    {
        methods.Bind<GetWorldBlocks, WorldBlocksView>((peer, request, stop) =>
            OnSceneAsync(peer, request.SoulId, request.SceneId, request.Version,
                soul => Task.FromResult(ReadWorldBlocks(soul)), stop));

        methods.Bind<GetSceneView, SceneView>((peer, request, stop) =>
            OnSceneAsync(peer, request.SoulId, request.SceneId, request.Version,
                soul => ReadAsync(soul, request.HasAfterRevision ? request.AfterRevision : null, stop,
                    request.HasAfterFrame ? request.AfterFrame : null), stop));

        methods.Bind<MoveScenePlayer, SceneView>((peer, request, stop) =>
            OnSceneAsync(peer, request.SoulId, request.SceneId, request.Version, async soul =>
            {
                var point = soul.Scene!.Entry as SceneSinglePoint;
                if (point?.IsDown(soul) == true)
                {
                    soul.Visit.ConsumeDownMove(request);
                }
                else if (point?.Hosting is { } hosting)
                {
                    await hosting.MoveAsync(soul, request, clock, stop);
                }
                else
                {
                    soul.Visit.Move(request.Dx, request.Dy, request.Sequence, soul.Scene!.Space, clock, point);
                }
                return await ReadAsync(soul, request.HasAfterRevision ? request.AfterRevision : null, stop,
                    request.HasAfterFrame ? request.AfterFrame : null);
            }, stop));

        methods.Bind<RetryChallengeWave, SceneView>((peer, request, stop) =>
            OnSceneAsync(peer, request.SoulId, request.SceneId, request.Version, async soul =>
            {
                var point = (SceneSinglePoint)soul.Scene!.Entry!;
                await point.RetryWaveAsync(soul, request, entities, stop);
                return await ReadAsync(soul, null, stop);
            }, stop));

        methods.Bind<AttackTarget, AttackResult>((peer, request, stop) =>
            OnSceneAsync(peer, request.SoulId, request.SceneId, request.Version,
                soul => Task.FromResult(soul.Visit.Attack(soul, request, clock)), stop));
    }

    private Task<TResult> OnSceneAsync<TResult>(PeerIdentity peer, string soulId, string sceneId, string version,
        Func<PlayerSoul, Task<TResult>> action, CancellationToken stop)
    {
        if (!ServerProcess.TryParse(peer.Name, out var process) || process.Type != ProcessType.GateSvr)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Only GateSvr may access a scene view."));
        }

        if (!IdText.IsValid(soulId) || !IdText.IsValid(sceneId) || !IdText.IsValid(version))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid soul, scene and visit IDs are required."));
        }

        return PeerRpcMethods.InvokeOnLogicAsync(logic, () =>
        {
            stop.ThrowIfCancellationRequested();
            if (entities.Find(soulId) is not PlayerSoul soul ||
                soul.Scene is not { Entry: not null } scene ||
                scene.Id != sceneId ||
                scene.FindMember(soulId) != soul ||
                soul.Visit.SceneId != sceneId ||
                soul.Visit.Version != version)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The admitted visit is no longer current."));
            }

            if (soul.Controller.Length != 0 && !soul.Controller.StartsWith(PlayerControlIdentity.GatePrefix(peer), StringComparison.Ordinal))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "This Gate generation does not control the Soul."));
            }

            // 到期后的首个输入也必须先结算预警，不能利用两次 AI tick 之间的空档躲避。
            (scene.Entry as SceneSinglePoint)?.SettleDueStrike(clock);
            return action(soul);
        }, stop);
    }

    private async Task<SceneView> ReadAsync(PlayerSoul soul, long? after, CancellationToken stop, long? afterFrame = null)
    {
        var scene = soul.Scene!;
        var edges = scene.ReadVisibilityChanges(soul.Id, after, out long revision, out bool reset);
        var view = new SceneView
        {
            SceneId = scene.Id,
            Version = soul.Visit.Version,
            SelfId = soul.Id,
            LastSequence = soul.Visit.LastSequence,
            Revision = revision,
            Reset = reset
        };

        var point = scene.Entry as SceneSinglePoint;
        if (point?.Mine != null && point.IsCombatMember(soul))
        {
            view.MineFloor = (int)soul.Floor;
        }
        view.DockBoard = point?.ReadDockMarker();
        if (point?.Raining is { } raining)
        {
            view.Raining = raining;
        }

        view.Fishing = soul.ReadFishing();
        view.Combat = point?.ReadCombat(soul);
        if (view.Combat?.Warning is { } warning)
        {
            warning.RemainingMs = Math.Max(0, warning.EndsAt - clock.GetUtcNow().ToUnixTimeMilliseconds());
        }
        view.Encounter = point?.Encounter;
        view.Entities.Add(Capture(soul, true));
        foreach (var member in scene.VisibleTo(soul.Id))
        {
            view.Entities.Add(Capture(member, false));
        }

        foreach (var change in edges)
        {
            var edge = new VisibilityEdge
            {
                Revision = change.Revision,
                ActorId = change.ActorId,
                Entered = change.Entered
            };
            if (change.Terminal)
            {
                edge.Dead = true;
                edge.Hp = 0;
            }
            view.Changes.Add(edge);
        }

        if (point?.Hosting is { } hosting)
        {
            view = await hosting.ReadAsync(soul, view, stop);
        }

        // 远端分块合并和属性可见性过滤完成后，再比较本次访问的最终视野。
        if (afterFrame.HasValue)
        {
            soul.Visit.EncodeFrame(view, afterFrame.Value);
        }
        return view;
    }

    internal static VisibleActor Capture(SceneMember member, bool owner)
    {
        var visible = (ISceneVisible)member;
        var actor = new VisibleActor
        {
            SpawnKey = member is SpawnedResident resident ? resident.Spawn.Key : "",
            Id = member.Id,
            Kind = visible.Kind,
            Name = visible.Name,
            X = visible.X,
            Y = visible.Y
        };
        if (member is SceneMonster monster)
        {
            actor.Hp = monster.Hp;
            actor.MaxHp = monster.MaxHp;
            actor.WaveTarget = (monster.Scene?.Entry as SceneSinglePoint)?.IsWaveMember(monster) == true;
            actor.Behavior = monster.Intent.ToString();
            actor.BehaviorStatus = monster.Status.ToString();
        }
        if (member is SceneResource { Spawn.Fishing.DeepWaterRainItem: { } rainy } rod)
        {
            actor.DeepFishing = new DeepFishingSpot { SunnyItem = rod.Spawn.ItemId, RainItem = rainy };
        }

        if (member is ISceneVisibleProperties source)
        {
            foreach (var (number, value) in source.Properties.CaptureVisible(owner).Fields)
            {
                actor.Properties.Add(number, value);
            }
        }

        return actor;
    }
}
