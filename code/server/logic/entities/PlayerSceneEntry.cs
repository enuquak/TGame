using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSceneEntry(ServerConfiguration configuration, ISceneDirectory directory, IEntityCalls calls, ServerNode? node = null)
{
    public void Bind(EntityMethods methods)
    {
        methods.BindRequest<Player, EnterMainWorld, SceneAdmission>((player, request, stop) => EnterMainAsync(player, stop, request));
        methods.BindRequest<Player, EnterDungeon, SceneAdmission>(EnterDungeonAsync);
        methods.BindRequest<Player, ExitDungeon, SceneAdmission>(ExitDungeonAsync);
    }

    public Task<SceneAdmission> EnterMainAsync(Player player, CancellationToken stop = default, EnterMainWorld? request = null)
    {
        return CallEntryAsync(player, MainWorld(), location => new AdmitPlayer
        {
            Combat = player.CombatStats(configuration),
            Controller = request?.Controller ?? "",
            DisplayName = request?.DisplayName ?? "",
            BaseId = player.BaseId,
            SoulId = player.SoulId,
            SceneId = location.SceneId
        }, null, stop);
    }

    public async Task<SceneAdmission> EnterDungeonAsync(Player player, EnterDungeon request, CancellationToken stop = default)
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

        bool receiptOnly = false;
        if (request.YardOwner.Length > 0)
        {
            if (dungeon.Yard == null || !IdText.IsValid(request.YardOwner) || player.Id == request.YardOwner)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "好友拜访需要对方的小院。");
            }
            if (node == null)
            {
                throw AccountDirectory.Error(StatusCode.Unavailable, "好友服务暂不可用。");
            }
            try
            {
                await node.CallPeerAsync<CharacterLocation>(PlayerService.FriendStorage(node),
                    new FindFriendYard { Visitor = player.Id, Owner = request.YardOwner }, stop);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound)
            {
                // Scene 也许已接纳上一次请求，只是回执丢失。允许确认该结果以便访客正常退出。
                receiptOnly = true;
            }
        }
        return await TransferAsync(player, dungeon, request.Version, request.RequestId, stop,
            request.YardOwner, receiptOnly, request.PartyCode);
    }

    public Task<SceneAdmission> ExitDungeonAsync(Player player, ExitDungeon request, CancellationToken stop = default) =>
        TransferAsync(player, MainWorld(), request.Version, request.RequestId, stop);

    private SceneDefinition MainWorld() => configuration.MainScene ??
        throw new RpcException(new Status(StatusCode.Unavailable, "No main scene is configured."));

    private Task<SceneAdmission> TransferAsync(Player player, SceneDefinition target, string version, string requestId,
        CancellationToken stop, string yardOwner = "", bool yardReceiptOnly = false, string partyCode = "")
    {
        if (!IdText.IsValid(version) || string.IsNullOrWhiteSpace(requestId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A visit version and request ID are required."));
        }

        return CallEntryAsync(player, target, location => new TransferPlayer
        {
            PartyCode = partyCode,
            YardOwner = yardOwner,
            YardReceiptOnly = yardReceiptOnly,
            BaseId = player.BaseId,
            SoulId = player.SoulId,
            SceneId = location.SceneId,
            Combat = player.CombatStats(configuration),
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
            !SceneAdmissionLocation.Matches(admission, location, scene) ||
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
        admission.SceneName = scene.Name;
        return admission;
    }
}
