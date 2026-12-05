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

    private static async Task<T> Call<T>(PeerRpcMethods methods, IMessage message, ProcessType type = ProcessType.GateSvr)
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

    private static Task<SceneView> View(PeerRpcMethods methods, PlayerSoul player, long? after = null)
    {
        var request = new GetSceneView { SoulId = player.Id, SceneId = player.Scene!.Id, Version = player.Visit.Version };
        if (after is { } revision)
        {
            request.AfterRevision = revision;
        }
        return Call<SceneView>(methods, request);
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
            calls[0].Hp != before.Hp - player.Scene!.Space.AttackDamage ||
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
