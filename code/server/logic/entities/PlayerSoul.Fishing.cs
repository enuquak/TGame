using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

// 鱼线只属于当前 Soul 的这次入场。资源库存和已受理收据仍由场景、Base 持有。
internal sealed class FishingCast(SceneResource target, string version, string requestId, long biteAt, long escapeAt, string deepWaterItem)
{
    internal SceneResource Target { get; } = target;
    internal string Version { get; } = version;
    internal string RequestId { get; } = requestId;
    internal string DeepWaterItem { get; } = deepWaterItem;
    internal FishingPhase Phase { get; set; } = FishingPhase.Waiting;
    internal Task<InteractionResult>? Delivery { get; set; }

    internal void RequireActive(PlayerSoul actor)
    {
        if (actor.Fishing != this)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Cast ended before confirmation."));
        }
        if (DeepWaterItem.Length > 0)
        {
            DeepFishing.RequireDockEnd((SceneSinglePoint)actor.Scene!.Entry!, actor);
        }
    }

    internal void Observe(long now)
    {
        if (Phase is not (FishingPhase.Waiting or FishingPhase.Bite))
        {
            return;
        }
        if (now >= escapeAt)
        {
            Phase = FishingPhase.Escaped;
        }
        else
        {
            Phase = now >= biteAt ? FishingPhase.Bite : FishingPhase.Waiting;
        }
    }
}

public sealed partial class PlayerSoul
{
    internal FishingCast? Fishing { get; set; }

    internal bool InReach(GridCell target, long radius)
    {
        long dx = (long)X - target.X;
        long dy = (long)Y - target.Y;
        return Math.Abs(dx) <= radius && Math.Abs(dy) <= radius && dx * dx + dy * dy <= radius * radius;
    }

    private void CheckFishingLocation()
    {
        if (Fishing is not { } line)
        {
            return;
        }
        if (Scene is not { } scene ||
            scene != line.Target.Scene ||
            Visit.Version != line.Version ||
            (line.DeepWaterItem.Length > 0 && (scene.Entry is not SceneSinglePoint point || !DeepFishing.CanStand(point, this))) ||
            !InReach(new GridCell(line.Target.X, line.Target.Y), scene.Space.InteractionRadius))
        {
            Fishing = null;
        }
    }

    internal FishingFloat? ReadFishing()
    {
        if (Fishing is not { } line || Scene?.Entry is not SceneSinglePoint point)
        {
            return null;
        }
        line.Observe(point.GameClock.GetUtcNow().ToUnixTimeMilliseconds());
        return new FishingFloat { TargetId = line.Target.Id, RequestId = line.RequestId, Phase = line.Phase, DeepWaterItem = line.DeepWaterItem };
    }
}
