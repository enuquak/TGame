using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions(LogicThread logic, EntityManager entities, IEntityCalls routes, ServerConfiguration configuration)
{
    public void Bind(PeerRpcMethods methods)
    {
        BindFarm(methods);
        BindDock(methods);
        BindGuide(methods);
        BindHarvestFair(methods);
        methods.Bind<InteractWithTarget, InteractionResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            if (string.IsNullOrWhiteSpace(request.RequestId) || !IdText.IsValid(request.TargetId))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid interaction target or request ID."));
            }

            return PeerRpcMethods.InvokeOnLogicAsync(logic, () => InteractAsync(peer, request, stop), stop);
        });
    }

    private (PlayerSoul Actor, SceneSinglePoint Point) RequireVisit(PeerIdentity peer, PlayerControl control,
        string sceneId, string version)
    {
        if (entities.Find(control.SoulId) is not PlayerSoul actor ||
            actor.BaseId != control.PlayerId ||
            actor.Controller != PlayerControlIdentity.ControllerId(peer, control))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Not the controlling Gate session."));
        }

        var scene = actor.Scene;
        if (scene?.Entry is not SceneSinglePoint point ||
            scene.Id != sceneId ||
            scene.FindMember(actor.Id) != actor ||
            actor.Visit.SceneId != scene.Id ||
            actor.Visit.Version != version)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Stale scene visit."));
        }

        return (actor, point);
    }

    private static void RequireReach(PlayerSoul actor, GridCell target, long radius)
    {
        if (!actor.InReach(target, radius))
        {
            throw new RpcException(new Status(StatusCode.OutOfRange, "Target is too far away."));
        }
    }

    private async Task<InteractionResult> InteractAsync(PeerIdentity peer, InteractWithTarget request, CancellationToken stop)
    {
        var (actor, point) = RequireVisit(peer, request.Control, request.SceneId, request.Version);
        if (point.Mine != null && actor.Visit.ReplayPassage(request) is { } replay)
        {
            return replay;
        }
        var scene = point.Scene;
        if (scene.FindMember(request.TargetId) is not SpawnedResident target || !scene.VisibleTo(actor.Id).Contains(target))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Target is outside this view."));
        }

        RequireReach(actor, new GridCell(target.X, target.Y), scene.Space.InteractionRadius);

        if (actor.Fishing is { } line && line.RequestId == request.RequestId && line.Target != target)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Request belongs to another fishing target."));
        }
        point.Hosting?.CheckRequest(actor.BaseId, request.RequestId, target.Id);
        var result = new InteractionResult { RequestId = request.RequestId, TargetId = target.Id, Version = request.Version };
        if (target is SceneResource { Spawn.Fishing: { } rod } spot)
        {
            var reply = await FishAsync(actor, point, spot, rod, request.Fishing, result, stop);
            RequireVisit(peer, request.Control, request.SceneId, request.Version);
            RequireReach(actor, new GridCell(spot.X, spot.Y), scene.Space.InteractionRadius);
            if (rod.DeepWaterRainItem != null)
            {
                DeepFishing.RequireDockEnd(point, actor);
            }
            return reply;
        }
        if (request.Fishing != FishingAction.None)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Target is not a rod fishing spot."));
        }
        if (target is MinePassage door)
        {
            return await UseMinePassageAsync(peer, request, actor, point, door, result, stop);
        }
        if (target is SceneNpc npc)
        {
            if (point.Hosting is { } npcHost && npcHost.Routed(npc.X, npc.Y))
            {
                await npcHost.RecallAsync(npc.X, npc.Y, stop);
                return await InteractAsync(peer, request, stop);
            }
            return await TalkAsync(point, actor, npc, result, stop);
        }

        if (target is not SceneResource resource)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Target cannot be harvested."));
        }

        return await HarvestAsync(actor, point, resource, result, stop);
    }

    private async Task<InteractionResult> HarvestAsync(PlayerSoul actor, SceneSinglePoint point, SceneResource resource,
        InteractionResult result, CancellationToken stop, FishingCast? line = null)
    {
        var requestId = result.RequestId;
        if (point.Properties.TalkTargets.ContainsKey(SceneSinglePoint.HarvestKey(actor.BaseId, requestId)))
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Request already used for dialogue."));
        }

        var prior = point.FindHarvest(actor.BaseId, requestId);
        if (prior != null && prior.ResourceId != resource.Id)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Request belongs to another resource."));
        }

        ResourceHarvest harvest;
        if (point.Hosting is { } hosting && hosting.Routed(resource.X, resource.Y))
        {
            harvest = await hosting.GatherAsync(actor, resource, requestId, stop, line);
        }
        else
        {
            harvest = point.ReserveHarvest(actor, resource, requestId, null, line);
        }
        if (!harvest.Accepted)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Resource depleted."));
        }

        line?.RequireActive(actor);
        return await SettleHarvestAsync(actor, point, harvest, result, stop);
    }

    private async Task<InteractionResult> SettleHarvestAsync(PlayerSoul actor, SceneSinglePoint point,
        ResourceHarvest harvest, InteractionResult result, CancellationToken stop)
    {
        if (!harvest.Delivered)
        {
            try
            {
                var receipt = await routes.CallAsync<SettlementReceipt>(actor.BaseId, new ApplyResourceSettlement
                {
                    BaseId = actor.BaseId, SettlementId = harvest.SettlementId, ItemId = harvest.ItemId, Quantity = harvest.Quantity
                }, stop);
                if (receipt.BaseId != actor.BaseId ||
                    receipt.SettlementId != harvest.SettlementId ||
                    receipt.ItemId != harvest.ItemId ||
                    receipt.Quantity != harvest.Quantity)
                {
                    throw new InvalidDataException("Inventory receipt conflicts with the reserved harvest.");
                }

                actor.ApplyCombatStats(receipt.Combat);
                harvest = point.ConfirmHarvest(actor.BaseId, harvest.RequestId, receipt.SettlementId, receipt.BalanceAfter);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                result.Pending = true;
            }
        }

        result.Harvest = new SettlementReceipt
        {
            BaseId = harvest.BaseId, ItemId = harvest.ItemId, Quantity = harvest.Quantity,
            SettlementId = harvest.SettlementId, BalanceAfter = harvest.BalanceAfter.GetValueOrDefault()
        };
        return result;
    }
}
