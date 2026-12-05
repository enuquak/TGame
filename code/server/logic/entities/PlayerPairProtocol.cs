using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public interface IPlayerPair
{
    string BaseId { get; }
    string SoulId { get; }
}

public static class PlayerPairProtocol
{
    public static void Bind(EntityMethods methods)
    {
        methods.BindRequest<IPlayerPair, GetPlayerPair, PlayerPair>((entity, _, stop) =>
        {
            stop.ThrowIfCancellationRequested();
            return Task.FromResult(new PlayerPair { BaseId = entity.BaseId, SoulId = entity.SoulId });
        });
    }
}
