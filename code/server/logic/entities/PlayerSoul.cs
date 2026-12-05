using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSoul : SceneMember, IPlayerPair
{
    public PlayerSoul(string id, string baseId) : base(id)
    {
        if (!IdText.IsValid(baseId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid Player ID is required."));
        }

        if (id == baseId)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Player and soul IDs must differ."));
        }

        BaseId = baseId;
    }

    public string BaseId { get; }
    public string SoulId => Id;

    internal void EnterScene(SceneInstance scene) => MoveTo(scene);

    protected override Task OnDestroyAsync(CancellationToken stop)
    {
        MoveTo(null);
        return Task.CompletedTask;
    }
}
