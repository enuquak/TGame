using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private async Task<InteractionResult> FishAsync(PlayerSoul actor, SceneSinglePoint point, SceneResource spot,
        FishingOptions rules, FishingAction action, InteractionResult result, CancellationToken stop)
    {
        if (action is not (FishingAction.Cast or FishingAction.Reel))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Use the fishing rod here."));
        }
        if (rules.DeepWaterRainItem != null)
        {
            DeepFishing.RequireDockEnd(point, actor);
        }

        var now = point.GameClock.GetUtcNow().ToUnixTimeMilliseconds();
        var line = actor.Fishing;
        line?.Observe(now);
        if (action == FishingAction.Cast)
        {
            if (line?.RequestId == result.RequestId && line.Target == spot)
            {
                result.FishingPhase = line.Phase;
                return result;
            }
            if (line?.Phase is FishingPhase.Waiting or FishingPhase.Bite or FishingPhase.Settling)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Another cast is active."));
            }
            if (point.FindHarvest(actor.BaseId, result.RequestId) != null ||
                point.Properties.TalkTargets.ContainsKey(SceneSinglePoint.HarvestKey(actor.BaseId, result.RequestId)))
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, "Cast request already used for another interaction."));
            }
            long biteAt = now + rules.WaitMilliseconds;
            var deepWaterItem = string.Empty;
            if (rules.DeepWaterRainItem is { } rainy)
            {
                bool raining = point.RainingAt(now) ??
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "Deep-water weather unavailable."));
                deepWaterItem = raining ? rainy : spot.Spawn.ItemId;
            }
            line = new FishingCast(spot, result.Version, result.RequestId, biteAt, biteAt + rules.BiteMilliseconds, deepWaterItem);
            actor.Fishing = line;
            result.FishingPhase = line.Phase;
            return result;
        }
        if (line?.RequestId != result.RequestId || line.Target != spot || line.Phase == FishingPhase.Caught)
        {
            // 回到岸边只能补交原先已扣量的结算，不能凭旧请求重新占一条鱼。
            var saved = point.FindHarvest(actor.BaseId, result.RequestId);
            if (saved is not { Accepted: true } || saved.ResourceId != spot.Id)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "No matching cast or reserved catch."));
            }
            await SettleHarvestAsync(actor, point, saved, result, stop);
            result.FishingPhase = result.Pending ? FishingPhase.Settling : FishingPhase.Caught;
            return result;
        }
        if (line.Phase == FishingPhase.Waiting)
        {
            line.Phase = FishingPhase.Early;
        }
        if (line.Phase is not (FishingPhase.Bite or FishingPhase.Settling))
        {
            result.FishingPhase = line.Phase;
            return result;
        }
        if (line.Delivery is { } pending)
        {
            return await pending.WaitAsync(stop);
        }

        // 先占住本次收竿，再让出逻辑线程等待块宿主或 Base。
        line.Delivery = DeliverCatchAsync(actor, point, line, result, stop);
        try
        {
            return await line.Delivery;
        }
        finally
        {
            line.Delivery = null;
        }
    }

    private async Task<InteractionResult> DeliverCatchAsync(PlayerSoul actor, SceneSinglePoint point, FishingCast line,
        InteractionResult result, CancellationToken stop)
    {
        line.Phase = FishingPhase.Settling;
        try
        {
            await HarvestAsync(actor, point, line.Target, result, stop, line);
            if (!result.Pending)
            {
                line.Phase = FishingPhase.Caught;
            }
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.ResourceExhausted)
        {
            line.Phase = FishingPhase.Empty;
        }
        line.RequireActive(actor);
        result.FishingPhase = line.Phase;
        return result;
    }
}
