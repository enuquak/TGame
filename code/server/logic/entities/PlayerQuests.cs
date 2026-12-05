using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public static class QuestProtocol
{
    public static void Bind(EntityMethods methods, ServerConfiguration config)
    {
        methods.BindRequest<Player, ConfirmedNpcTalk, QuestEventResult>((player, request, stop) =>
            player.ApplyQuestEventAsync(request.BaseId, request.EventId, QuestEventSource.Talk, request.NpcId, config, stop));
        methods.BindRequest<Player, ConfirmedGather, QuestEventResult>((player, request, stop) =>
            player.ReplayGatherAsync(request, config, stop));
    }
}

public sealed partial class Player
{
    internal async Task<QuestEventResult> ReplayGatherAsync(ConfirmedGather request, ServerConfiguration config,
        CancellationToken stop)
    {
        RequireOwner(request.BaseId);
        if (!properties.Settlements.TryGetValue(request.SettlementId, out var receipt))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No matching inventory receipt."));
        }

        await Archive.SaveAsync(stop);
        return await ApplyQuestEventAsync(Id, request.SettlementId, QuestEventSource.Gather, receipt.ItemId, config, stop);
    }

    internal Task<QuestEventResult> ApplyQuestEventAsync(string owner, string eventId, QuestEventSource source,
        string target, ServerConfiguration config, CancellationToken stop)
    {
        RequireOwner(owner);
        stop.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(target))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A confirmed event requires an ID and target."));
        }

        var result = new QuestEventResult { EventId = eventId, Source = source.ToString(), TargetId = target };
        foreach (var (id, definition) in config.Quests)
        {
            var step = definition.Steps[0];
            if (step.Source == source && step.Target == target)
            {
                result.MatchedSteps.Add(id, 1);
            }
        }

        return Task.FromResult(result);
    }
}
