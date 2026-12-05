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
