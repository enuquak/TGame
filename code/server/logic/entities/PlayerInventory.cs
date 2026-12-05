using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private void RequireOwner(string baseId)
    {
        if (baseId != Id)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Player ownership mismatch."));
        }
    }

    internal async Task<InventorySnapshot> ReadInventoryAsync(string owner, ServerConfiguration config,
        CancellationToken stop)
    {
        RequireOwner(owner);
        var snapshot = new InventorySnapshot { BaseId = Id };
        foreach (var (itemId, quantity) in properties.Inventory)
        {
            snapshot.Items.Add(new InventoryStack
            {
                ItemId = itemId,
                DisplayName = config.Items[itemId],
                Quantity = quantity
            });
        }

        // 先取得快照，再等待该批修改持久化。等待中的新变更属于下一次查询。
        await Archive.SaveAsync(stop);
        snapshot.ArchiveVersion = Archive.DatabaseVersion;
        return snapshot;
    }
}
