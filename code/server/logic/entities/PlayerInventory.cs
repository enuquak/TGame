using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    internal async Task<SettlementReceipt> SettleAsync(ApplyResourceSettlement request, ServerConfiguration config,
        CancellationToken stop)
    {
        RequireOwner(request.BaseId);
        stop.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.SettlementId) || request.Quantity <= 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid settlement ID or quantity."));
        }

        if (properties.Settlements.TryGetValue(request.SettlementId, out var saved))
        {
            if (saved.ItemId != request.ItemId || saved.Quantity != request.Quantity)
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, "Conflicting resource settlement."));
            }
        }
        else
        {
            if (!config.Items.ContainsKey(request.ItemId))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Unknown resource item."));
            }

            properties.Inventory.TryGetValue(request.ItemId, out var balance);
            if (balance > long.MaxValue - request.Quantity)
            {
                throw new RpcException(new Status(StatusCode.OutOfRange, "Inventory balance overflow."));
            }

            saved = new SavedSettlementState(logic, schema)
            {
                ItemId = request.ItemId,
                Quantity = request.Quantity,
                BalanceAfter = balance + request.Quantity
            };
            // 两次修改间不让出逻辑线程，同一实体写入同时包含库存与收据。
            properties.Settlements.Add(request.SettlementId, saved);
            properties.Inventory[request.ItemId] = saved.BalanceAfter;
        }

        // 重投也等待保存。上次可能已经修改内存，但数据库确认仍未知。
        await Archive.SaveAsync(stop);
        await ApplyQuestEventAsync(Id, request.SettlementId, QuestEventSource.Gather, saved.ItemId, config, stop);
        return new SettlementReceipt
        {
            SettlementId = request.SettlementId,
            BaseId = Id,
            ItemId = saved.ItemId,
            Quantity = saved.Quantity,
            BalanceAfter = saved.BalanceAfter
        };
    }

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
