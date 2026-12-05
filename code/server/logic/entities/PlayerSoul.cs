using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSoul : SceneMember, IPlayerPair
{
    public PlayerSoul(string id, string baseId, LogicThread logic, IdGenerator ids) : base(id)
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
        Visit = new SceneVisit(logic, ids);
    }

    public string BaseId { get; }
    public string SoulId => Id;
    public SceneVisit Visit { get; }

    internal void EnterScene(SceneInstance scene)
    {
        if (Scene == scene)
        {
            return;
        }

        var point = scene.Entry ?? throw new RpcException(new Status(StatusCode.Unavailable, "Scene entry is closed."));
        MoveTo(scene);
        try
        {
            Visit.Start(scene.Id, point.Id);
        }
        catch
        {
            MoveTo(null);
            throw;
        }
    }

    protected override Task OnDestroyAsync(CancellationToken stop)
    {
        Visit.Close();
        return Task.CompletedTask;
    }
}
