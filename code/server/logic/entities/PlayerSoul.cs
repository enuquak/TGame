using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSoul : EntityBase, IPlayerPair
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
}
