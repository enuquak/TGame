using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions(LogicThread logic, EntityManager entities, IEntityCalls routes)
{
    public void Bind(PeerRpcMethods methods)
    {
        methods.Bind<InteractWithTarget, InteractionResult>((peer, request, stop) =>
        {
            PlayerControlIdentity.Validate(peer, request.Control);
            if (string.IsNullOrWhiteSpace(request.RequestId) || !IdText.IsValid(request.TargetId))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid interaction target or request ID."));
            }

            return logic.InvokeAsync(() => InteractAsync(peer, request, stop), stop);
        });
    }

    private async Task<InteractionResult> InteractAsync(PeerIdentity peer, InteractWithTarget request, CancellationToken stop)
    {
        var control = request.Control;
        if (entities.Find(control.SoulId) is not PlayerSoul actor ||
            actor.BaseId != control.PlayerId ||
            actor.Controller != PlayerControlIdentity.ControllerId(peer, control))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Not the controlling Gate session."));
        }

        var scene = actor.Scene;
        if (scene?.Entry is not SceneSinglePoint point ||
            scene.Id != request.SceneId ||
            scene.FindMember(actor.Id) != actor ||
            actor.Visit.SceneId != scene.Id ||
            actor.Visit.Version != request.Version)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Stale scene visit."));
        }

        if (scene.FindMember(request.TargetId) is not SpawnedResident target || !scene.VisibleTo(actor.Id).Contains(target))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Target is outside this view."));
        }

        long dx = (long)actor.X - target.X;
        long dy = (long)actor.Y - target.Y;
        long radius = scene.Space.InteractionRadius;
        if (dx * dx + dy * dy > radius * radius)
        {
            throw new RpcException(new Status(StatusCode.OutOfRange, "Target is too far away."));
        }

        point.Hosting?.CheckRequest(actor.BaseId, request.RequestId, target.Id);
        var result = new InteractionResult { RequestId = request.RequestId, TargetId = target.Id, Version = request.Version };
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

        if (point.Properties.TalkTargets.ContainsKey(SceneSinglePoint.HarvestKey(actor.BaseId, request.RequestId)))
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Request already used for dialogue."));
        }

        var prior = point.FindHarvest(actor.BaseId, request.RequestId);
        if (prior != null && prior.ResourceId != resource.Id)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Request belongs to another resource."));
        }

        ResourceHarvest harvest;
        if (point.Hosting is { } hosting && hosting.Routed(resource.X, resource.Y))
        {
            harvest = await hosting.GatherAsync(actor, resource, request.RequestId, stop);
        }
        else
        {
            harvest = point.ReserveHarvest(actor, resource, request.RequestId);
        }
        if (!harvest.Accepted)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Resource depleted."));
        }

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
                harvest = point.ConfirmHarvest(actor.BaseId, request.RequestId, receipt.SettlementId, receipt.BalanceAfter);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                result.Pending = true;
            }
        }

        result.Harvest = new SettlementReceipt
        {
            BaseId = actor.BaseId, ItemId = harvest.ItemId, Quantity = harvest.Quantity,
            SettlementId = harvest.SettlementId, BalanceAfter = harvest.BalanceAfter.GetValueOrDefault()
        };
        return result;
    }
}
