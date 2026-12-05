using TGame.Business;

namespace TGame.Server.Gate;

public interface IGatePlayerActions
{
    Task<PlayerInventoryView> ReadInventoryAsync(Guid sessionId, GatePlayer player, CancellationToken stop);
}
