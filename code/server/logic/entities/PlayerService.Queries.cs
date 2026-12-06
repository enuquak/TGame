
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    private void BindQueries(PeerRpcMethods methods, EntityDispatcher local)
    {
        methods.Bind<ReadGateQuests, QuestSnapshot>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, id => local.CallAsync<QuestSnapshot>(id,
                new GetQuests { OwnerBaseId = id, SceneKey = owners[id].Admission?.SceneName ?? string.Empty }, stop), stop), queueOnReceive: true);

        methods.Bind<ReadGateInventory, PlayerInventoryView>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, async id => new PlayerInventoryView
            {
                Catalog = await local.CallAsync<ItemCatalog>(id, new GetItemCatalog(), stop),
                Inventory = await local.CallAsync<InventorySnapshot>(id, new GetInventory { OwnerBaseId = id }, stop)
            }, stop), queueOnReceive: true);
    }

    private Task<T> ReadOwnedAsync<T>(PeerIdentity peer, PlayerControl control, Func<string, Task<T>> read,
        CancellationToken stop)
    {
        PlayerControlIdentity.Validate(peer, control);
        return WithPlayerAsync(control.PlayerId, () =>
        {
            if (!owners.TryGetValue(control.PlayerId, out var owner) ||
                owner.Closing ||
                owner.Gate != peer ||
                !owner.Control.Equals(control))
            {
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "Not the controlling Gate session.");
            }

            return read(control.PlayerId);
        }, stop);
    }
}
