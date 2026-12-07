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
            // 在同一次实体存档中提交经验、库存和收据。
            RewardHarvest(request.Quantity, config);
            properties.Settlements.Add(request.SettlementId, saved);
            properties.Inventory[request.ItemId] = saved.BalanceAfter;
        }

        var combat = CombatStats(config);
        // 重投也等待保存。上次可能已经修改内存，但数据库确认仍未知。
        await Archive.SaveAsync(stop);
        await ApplyQuestEventAsync(Id, request.SettlementId, QuestEventSource.Gather, saved.ItemId, config, stop);
        return new SettlementReceipt
        {
            Combat = combat,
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
        CancellationToken stop, TimeProvider? clock = null)
    {
        RequireOwner(owner);
        stop.ThrowIfCancellationRequested();
        SettleFarmShipments(config.MarketCurrency, (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds());
        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }

        var snapshot = new InventorySnapshot { BaseId = Id, ArchiveVersion = Archive.DatabaseVersion, CopperPickaxe = properties.CopperPickaxe };
        foreach (var (itemId, quantity) in properties.Inventory)
        {
            snapshot.Items.Add(new InventoryStack
            {
                ItemId = itemId,
                DisplayName = config.Items.GetValueOrDefault(itemId, itemId),
                Quantity = quantity
            });
        }

        return snapshot;
    }
}
