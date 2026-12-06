using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public static class InventoryProtocol
{
    public static void Bind(EntityMethods methods, ServerConfiguration configuration, TimeProvider? clock = null)
    {
        methods.BindRequest<Player, ApplyResourceSettlement, SettlementReceipt>((player, request, stop) =>
            player.SettleAsync(request, configuration, stop));

        methods.BindRequest<Player, GetInventory, InventorySnapshot>((player, request, stop) =>
            player.ReadInventoryAsync(request.OwnerBaseId, configuration, stop, clock));

        methods.BindRequest<Player, GetItemCatalog, ItemCatalog>((_, _, stop) =>
        {
            stop.ThrowIfCancellationRequested();
            var catalog = new ItemCatalog();
            foreach (var (id, name) in configuration.Items)
            {
                catalog.Names.Add(id, name);
            }

            return Task.FromResult(catalog);
        });
    }
}
