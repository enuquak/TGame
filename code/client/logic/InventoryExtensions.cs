using TGame.Business;

namespace TGame.Client;

public static class InventoryExtensions
{
    public static string ItemName(this PlayerInventoryView bag, string id) =>
        bag.Catalog.Names.GetValueOrDefault(id, id);

    public static long Stock(this PlayerInventoryView bag, string id) =>
        bag.Inventory.Items.FirstOrDefault(row => row.ItemId == id)?.Quantity ?? 0;
}
