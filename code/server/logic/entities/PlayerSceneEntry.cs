using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSceneEntry(ServerConfiguration configuration, ISceneDirectory directory, IEntityCalls calls)
{
    public void Bind(EntityMethods methods)
    {
        methods.BindRequest<Player, EnterMainWorld, SceneAdmission>((player, _, stop) => EnterMainAsync(player, stop));
        methods.BindRequest<Player, EnterDungeon, SceneAdmission>(EnterDungeonAsync);
        methods.BindRequest<Player, ExitDungeon, SceneAdmission>(ExitDungeonAsync);
    }

    // Gate 已连接玩家所在 BaseSvr。通过本地实体分派保留 Player 生命周期和逻辑线程约束。
    public static void BindGate(ServerNode node, EntityDispatcher local)
    {
        node.Methods.Bind<PlayerSceneRequest, SceneAdmission>((peer, request, stop) =>
        {
            if (ServerProcess.Parse(peer.Name).Type != ProcessType.GateSvr)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Only GateSvr can call this player entry."));
            }

            IMessage operation = request.OperationCase switch
            {
                PlayerSceneRequest.OperationOneofCase.EnterMainWorld => request.EnterMainWorld,
                PlayerSceneRequest.OperationOneofCase.EnterDungeon => request.EnterDungeon,
                PlayerSceneRequest.OperationOneofCase.ExitDungeon => request.ExitDungeon,
                _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "A scene operation is required."))
            };
            return local.CallAsync<SceneAdmission>(request.BaseId, operation, stop);
        });
    }

    public Task<SceneAdmission> EnterMainAsync(Player player, CancellationToken stop = default)
    {
        return CallEntryAsync(player, MainWorld(), location => new AdmitPlayer
        {
            BaseId = player.BaseId,
            SoulId = player.SoulId,
            SceneId = location.SceneId
        }, null, stop);
    }

    public Task<SceneAdmission> EnterDungeonAsync(Player player, EnterDungeon request, CancellationToken stop = default)
    {
        var dungeon = configuration.DefaultDungeon;
        if (request.Dungeon.Length > 0)
        {
            dungeon = configuration.Scenes.GetValueOrDefault(request.Dungeon);
        }

        if (dungeon?.Kind != SceneKind.Dungeon)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Specify a configured dungeon."));
        }

        if (dungeon.Host != MainWorld().Host)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Dungeon belongs to another host."));
        }

        return TransferAsync(player, dungeon, request.Version, request.RequestId, stop);
    }

    public Task<SceneAdmission> ExitDungeonAsync(Player player, ExitDungeon request, CancellationToken stop = default) =>
        TransferAsync(player, MainWorld(), request.Version, request.RequestId, stop);

    private SceneDefinition MainWorld() => configuration.MainScene ??
        throw new RpcException(new Status(StatusCode.Unavailable, "No main scene is configured."));

    private Task<SceneAdmission> TransferAsync(Player player, SceneDefinition target, string version, string requestId,
        CancellationToken stop)
    {
        if (!IdText.IsValid(version) || string.IsNullOrWhiteSpace(requestId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A visit version and request ID are required."));
        }

        return CallEntryAsync(player, target, location => new TransferPlayer
        {
            BaseId = player.BaseId,
            SoulId = player.SoulId,
            SceneId = location.SceneId,
            Version = version,
            RequestId = requestId,
            Destination = target.Kind == SceneKind.World
                ? TransferPlayer.Types.Destination.World
                : TransferPlayer.Types.Destination.Dungeon
        }, version, stop);
    }

    private async Task<SceneAdmission> CallEntryAsync(Player player, SceneDefinition scene,
        Func<SceneLocation, IMessage> createRequest, string? previousVersion, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var location = await directory.ResolveAsync(scene, stop) ??
            throw new RpcException(new Status(StatusCode.Unavailable, $"Scene {scene.Name} has no entry."));

        var admission = await calls.CallAsync<SceneAdmission>(location.EntryId, createRequest(location), stop);
        if (admission.BaseId != player.BaseId ||
            admission.SoulId != player.SoulId ||
            admission.SceneId != location.SceneId ||
            admission.EntryId != location.EntryId ||
            admission.Version == previousVersion ||
            !IdText.IsValid(admission.Version))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Scene admission does not match the request."));
        }

        // 准入期间入口可能已撤销或被新实例替换。
        var current = await directory.ResolveAsync(scene, stop);
        if (current != location)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, $"Scene {scene.Name} entry changed during admission."));
        }

        stop.ThrowIfCancellationRequested();
        return admission;
    }
}
