using TGame.Business;

namespace TGame.Server.Gate;

public sealed partial class ServerGatePlayerBackend : IGatePlayerActions
{
    public Task<PlayerInventoryView> ReadInventoryAsync(Guid sessionId, GatePlayer player, CancellationToken stop) =>
        CallAsync<PlayerInventoryView>(player.BaseHost, new ReadGateInventory { Control = Control(Get(sessionId), player) }, stop);
}
