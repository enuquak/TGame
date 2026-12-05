using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSceneEntry(ServerConfiguration configuration, ISceneDirectory directory, IEntityCalls calls)
{
    public void Bind(EntityMethods methods)
    {
        methods.BindRequest<Player, EnterMainWorld, SceneAdmission>((player, _, stop) => EnterMainAsync(player, stop));
    }

    public async Task<SceneAdmission> EnterMainAsync(Player player, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        var scene = configuration.MainScene ??
            throw new RpcException(new Status(StatusCode.Unavailable, "No main scene is configured."));
        var location = await directory.ResolveAsync(scene, stop) ??
            throw new RpcException(new Status(StatusCode.Unavailable, $"Scene {scene.Name} has no entry."));

        var request = new AdmitPlayer
        {
            BaseId = player.BaseId,
            SoulId = player.SoulId,
            SceneId = location.SceneId
        };
        var admission = await calls.CallAsync<SceneAdmission>(location.EntryId, request, stop);
        if (admission.BaseId != request.BaseId ||
            admission.SoulId != request.SoulId ||
            admission.SceneId != location.SceneId ||
            admission.EntryId != location.EntryId ||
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
