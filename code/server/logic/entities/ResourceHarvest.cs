using Grpc.Core;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed record ResourceHarvest(string BaseId, string RequestId, string ResourceId, long Round,
    string SettlementId, string ItemId, long Quantity, long? BalanceAfter)
{
    public bool Accepted => SettlementId.Length > 0;
    public bool Delivered => BalanceAfter.HasValue;
}

public sealed partial class SceneSinglePoint
{
    // BaseId 是规范十进制，首个分隔符之后的整个字符串都是请求号。
    internal static string HarvestKey(string baseId, string requestId)
    {
        if (!IdText.IsValid(baseId) || string.IsNullOrWhiteSpace(requestId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A role ID and request ID are required."));
        }
        return $"{baseId}/{requestId}";
    }

    public ResourceHarvest? FindHarvest(string baseId, string requestId)
    {
        logic.VerifyAccess();
        var key = HarvestKey(baseId, requestId);
        return Properties.HarvestRecords.TryGetValue(key, out var saved) ? Receipt(saved) : null;
    }

    public ResourceHarvest ReserveHarvest(PlayerSoul actor, SceneResource target, string requestId, long? expectedRound = null) =>
        ReserveHarvest(actor, target, requestId, expectedRound, null);

    internal ResourceHarvest ReserveHarvest(PlayerSoul actor, SceneResource target, string requestId, long? expectedRound, FishingCast? line)
    {
        logic.VerifyAccess();
        if (Scene.Entry != this || actor.Scene != Scene || target.Scene != Scene)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Role and resource must be in this scene."));
        }
        if (actor.Floor != target.Floor)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "角色与资源位于不同楼层。");
        }
        if (target.Floor == SceneFloor.Lower)
        {
            if (!Properties.MineOpen || !IsCombatMember(actor) || IsDown(actor))
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "当前无法采掘下层矿脉。");
            }
            if (!actor.InReach(new GridCell(target.X, target.Y), Scene.Space.InteractionRadius))
            {
                throw AccountDirectory.Error(StatusCode.OutOfRange, "请走近下层矿脉。");
            }
        }

        if (Hosting?.Routed(target.X, target.Y) == true)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Resource belongs to a fenced World block."));
        }
        line?.RequireActive(actor);
        var item = DeepFishing.GrantItem(target.Spawn, line?.DeepWaterItem);
        var key = HarvestKey(actor.BaseId, requestId);
        if (Properties.HarvestRecords.TryGetValue(key, out var saved))
        {
            if (saved.ResourceId != target.Id || (expectedRound.HasValue && expectedRound != saved.Round))
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, "Conflicting harvest request."));
            }
            return Receipt(saved);
        }

        var now = GameClock.GetUtcNow();
        RefillIfDue(target.Spawn, target.Stock, now.ToUnixTimeMilliseconds());
        var round = expectedRound ?? target.Stock.Round;
        saved = new HarvestRecordState(logic, schema)
        {
            BaseId = actor.BaseId,
            RequestId = requestId,
            ResourceId = target.Id,
            Round = round
        };

        // 此段不让出场景逻辑线程；耗尽或轮次不匹配的请求也记住首次结果。
        if (TryConsume(target, round, now))
        {
            saved.SettlementId = Guid.NewGuid().ToString("N");
            saved.ItemId = item;
            saved.Quantity = target.Spawn.YieldQuantity;
        }
        Properties.HarvestRecords.Add(key, saved);
        return Receipt(saved);
    }

    public ResourceHarvest ConfirmHarvest(string baseId, string requestId, string settlementId, long balanceAfter)
    {
        logic.VerifyAccess();
        var key = HarvestKey(baseId, requestId);
        if (!Properties.HarvestRecords.TryGetValue(key, out var saved) ||
            !saved.HasSettlementId ||
            saved.SettlementId != settlementId ||
            balanceAfter < saved.Quantity ||
            (saved.HasBalanceAfter && saved.BalanceAfter != balanceAfter))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Inventory receipt does not match this harvest."));
        }

        saved.BalanceAfter = balanceAfter;
        return Receipt(saved);
    }

    private static ResourceHarvest Receipt(HarvestRecordState saved) => new(
        saved.BaseId, saved.RequestId, saved.ResourceId, saved.Round, saved.SettlementId, saved.ItemId,
        saved.Quantity, saved.HasBalanceAfter ? saved.BalanceAfter : null);
}
