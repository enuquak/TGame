using System.Globalization;
using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private void TradeFarm(FarmCommand cmd, FarmCropOptions crop, string currency, long now, long dueAt)
    {
        if (cmd.Operation == FarmOperation.Buy)
        {
            long cost = (long)crop.BuyPrice * cmd.Quantity;
            var seeds = AddFarmAmount(Balance(crop.SeedItem), cmd.Quantity);
            if (!SettleFarmShipments(currency, now, -cost))
            {
                throw FarmError(StatusCode.FailedPrecondition, "游戏币不足。");
            }
            properties.Inventory[crop.SeedItem] = seeds;
            return;
        }

        ShipFarmItem(crop.ProduceItem, cmd.Quantity, crop.ShipPrice, dueAt);
    }

    private void ShipFarmItem(string item, int quantity, int unitPrice, long dueAt)
    {
        var available = Balance(item);
        if (available < quantity)
        {
            throw FarmError(StatusCode.FailedPrecondition, "背包中的收成不足。");
        }
        long payment = (long)unitPrice * quantity;
        // 调整日长时，旧货款仍按原日界到账；新货款可有不同的到期时刻。
        var dueKey = dueAt.ToString(CultureInfo.InvariantCulture);
        var shipments = properties.FarmShipments;
        AddFarmAmount(shipments.Values.Sum(), payment);
        shipments.TryGetValue(dueKey, out var previous);
        shipments[dueKey] = previous + payment;
        properties.Inventory[item] = available - quantity;
    }

    private bool SettleFarmShipments(string? currency, long now, long debit = 0)
    {
        var shipments = properties.FarmShipments;
        if (currency == null || (shipments.Count == 0 && debit == 0))
        {
            return true;
        }

        var due = shipments.Where(pair => long.Parse(pair.Key, CultureInfo.InvariantCulture) <= now).ToArray();
        if (due.Length == 0 && debit == 0)
        {
            return true;
        }

        // 先算净额；余额接近上限时，仍允许用同一次扣款腾出空间。
        Int128 funds = (Int128)Balance(currency) + due.Sum(pair => pair.Value);
        bool canSpend = funds + debit >= 0;
        var remaining = canSpend ? funds + debit : funds;
        if (remaining > long.MaxValue)
        {
            throw FarmError(StatusCode.OutOfRange, "游戏币余额超过容量。");
        }
        if (due.Length > 0 || canSpend)
        {
            properties.Inventory[currency] = (long)remaining;
            foreach (var entry in due)
            {
                shipments.Remove(entry.Key);
            }
        }
        return canSpend;
    }
}
