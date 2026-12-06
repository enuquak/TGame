using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Transport;

internal static class CombatChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    internal static async Task<T> Call<T>(PeerRpcMethods methods, IMessage message, ProcessType type = ProcessType.GateSvr)
        where T : IMessage<T>, new()
    {
        var peer = new PeerIdentity(new ServerProcess(type, 1).Name, 1);
        var request = new RpcRequest { RequestId = Guid.NewGuid().ToString("N"), Payload = Any.Pack(message) };
        var reply = await methods.DispatchAsync(peer, request, default);
        return PeerLink.ReadReply<T>(reply);
    }

    private static AttackTarget Target(PlayerSoul player, SceneMonster monster) => new()
    {
        SoulId = player.Id, SceneId = player.Scene!.Id, Version = player.Visit.Version, TargetId = monster.Id, Sequence = 1
    };

    internal static Task<SceneView> View(PeerRpcMethods methods, PlayerSoul player, long? after = null)
    {
        var request = new GetSceneView { SoulId = player.Id, SceneId = player.Scene!.Id, Version = player.Visit.Version };
        if (after is { } revision)
        {
            request.AfterRevision = revision;
        }
        return Call<SceneView>(methods, request);
    }

    internal static async Task DeathAsync(LogicThread logic, EntityManager entities, PlayerSoul player,
        PlayerSoul witness, SceneMonster monster)
    {
        var clock = new Clock();
        var methods = new PeerRpcMethods();
        new SceneViewService(logic, entities, clock).Bind(methods);
        var request = Target(player, monster);
        var scene = player.Scene!;
        var rules = scene.Space;
        await player.Visit.ReportPositionAsync(request.Version, _ => Task.FromResult((monster.X, monster.Y)));
        var initial = await View(methods, witness);
        while (monster.Hp > rules.AttackDamage)
        {
            await Call<AttackResult>(methods, request);
            clock.Milliseconds += rules.AttackIntervalMilliseconds;
            request.Sequence++;
        }

        var terminal = await Task.WhenAll(Call<AttackResult>(methods, request), Call<AttackResult>(methods, request));
        var location = (monster.X, monster.Y);
        monster.Tick(scene);
        var ended = await View(methods, witness, initial.Revision);
        var edge = ended.Changes.Single(change => change.ActorId == monster.Id);
        if (!terminal[0].Equals(terminal[1]) ||
            terminal[0].KilledSceneId != scene.Id ||
            terminal[0].KilledSpawn != monster.Spawn.Key ||
            !terminal[0].Dead ||
            terminal[0].Hp != 0 ||
            ended.Entities.Any(actor => actor.Id == monster.Id) ||
            edge.Entered || !edge.Dead || !edge.HasHp || edge.Hp != 0 ||
            (monster.X, monster.Y) != location)
        {
            throw new Exception("Lethal replay must produce one terminal edge and no living actor.");
        }

        request.Sequence++;
        clock.Milliseconds += rules.AttackIntervalMilliseconds;
        var dead = await Call<AttackResult>(methods, request);
        var after = await View(methods, witness, ended.Revision);
        if (dead.KilledSpawn.Length != 0 || dead.Accepted || !dead.Dead || dead.Reason != "dead" || after.Changes.Count != 0)
        {
            throw new Exception("A dead monster cannot accept another hit or publish another edge.");
        }

        await entities.DestroyAsync(monster.Id);
        request.Sequence++;
        if ((await Call<AttackResult>(methods, request)).Reason != "target_unavailable" ||
            (await View(methods, witness, after.Revision)).Changes.Count != 0)
        {
            throw new Exception("Removing a dead target must preserve its final AOI state.");
        }
    }

    internal static async Task DamageAsync(LogicThread logic, EntityManager entities, PlayerSoul player,
        PlayerSoul witness, SceneMonster monster)
    {
        var methods = new PeerRpcMethods();
        new SceneViewService(logic, entities, new Clock()).Bind(methods);
        var request = Target(player, monster);
        var before = (await View(methods, witness)).Entities.Single(actor => actor.Id == monster.Id);
        await player.Visit.ReportPositionAsync(request.Version, _ => Task.FromResult((monster.X, monster.Y)));
        var calls = await Task.WhenAll(Call<AttackResult>(methods, request), Call<AttackResult>(methods, request));
        var self = (await View(methods, player)).Entities.Single(actor => actor.Id == monster.Id);
        var other = (await View(methods, witness)).Entities.Single(actor => actor.Id == monster.Id);
        if (!calls[0].Hit ||
            !calls[0].Equals(calls[1]) ||
            calls[0].Hp != before.Hp - player.BaseAttack ||
            calls[0].Hp != self.Hp ||
            self.Hp != other.Hp ||
            self.MaxHp != before.MaxHp)
        {
            throw new Exception("Concurrent replay must cause one hit with matching HP for both observers.");
        }
    }

    internal static async Task AdmissionAsync(LogicThread logic, EntityManager entities, PlayerSoul player, SceneMonster monster)
    {
        var clock = new Clock();
        var methods = new PeerRpcMethods();
        new SceneViewService(logic, entities, clock).Bind(methods);
        var request = Target(player, monster);
        var far = await Call<AttackResult>(methods, request);
        await player.Visit.ReportPositionAsync(request.Version, _ => Task.FromResult((monster.X, monster.Y)));
        if (far.Reason != "out_of_range" || !far.Equals(await Call<AttackResult>(methods, request)))
        {
            throw new Exception("An out-of-range rejection must replay after moving into range.");
        }

        request.Sequence++;
        var first = await Call<AttackResult>(methods, request);
        request.Sequence++;
        var early = await Call<AttackResult>(methods, request);
        clock.Milliseconds += player.Scene!.Space.AttackIntervalMilliseconds;
        if (!first.Accepted || early.Reason != "cooldown" || !early.Equals(await Call<AttackResult>(methods, request)))
        {
            throw new Exception("Server time must control attack cadence.");
        }

        async Task RequireError(ProcessType type, StatusCode code)
        {
            try
            {
                await Call<AttackResult>(methods, request, type);
                throw new Exception("Unauthorized attack succeeded.");
            }
            catch (RpcException error) when (error.StatusCode == code)
            {
            }
        }

        await RequireError(ProcessType.BaseSvr, StatusCode.PermissionDenied);
        player.TryLeaveScene(request.SceneId, request.Version);
        await RequireError(ProcessType.GateSvr, StatusCode.FailedPrecondition);
    }
}
