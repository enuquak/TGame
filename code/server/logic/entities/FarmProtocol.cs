using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public static class FarmProtocol
{
    public static void Bind(EntityMethods methods, ServerConfiguration config, TimeProvider clock)
    {
        methods.BindRequest<Player, ApplyFarmCommand, FarmResult>((player, request, stop) =>
            player.ApplyFarmAsync(request, config, clock, stop));
    }
}
