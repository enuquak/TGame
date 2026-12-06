using Google.Protobuf;
using Grpc.Core;
using TGame.Server.Logic.Properties;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public static class QuestProtocol
{
    public static void Bind(EntityMethods methods, ServerConfiguration config)
    {
        methods.BindRequest<Player, ConfirmedNpcTalk, QuestEventResult>((player, request, stop) =>
            player.ApplyQuestEventAsync(request.BaseId, request.EventId, QuestEventSource.Talk, request.NpcId, config, stop, request.SceneKey));
        methods.BindRequest<Player, ConfirmedDungeonCleared, QuestEventResult>((player, request, stop) =>
        {
            if (!IdText.IsValid(request.SceneId) || request.EventId != request.SceneId ||
                config.Scenes.GetValueOrDefault(request.DungeonKey)?.Kind != SceneKind.Dungeon)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid dungeon completion."));
            }
            return player.ApplyQuestEventAsync(request.BaseId, request.EventId, QuestEventSource.DungeonCleared,
                request.DungeonKey, config, stop);
        });
        methods.BindRequest<Player, GetQuests, QuestSnapshot>((player, request, stop) =>
            player.ReadQuestsAsync(request.OwnerBaseId, config, stop, request.SceneKey));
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

    internal async Task<QuestEventResult> ApplyQuestEventAsync(string owner, string eventId, QuestEventSource source,
        string target, ServerConfiguration config, CancellationToken stop, string sceneKey = "")
    {
        RequireOwner(owner);
        stop.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(target))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A confirmed event requires an ID and target."));
        }

        var key = $"{source}:{eventId}";
        if (properties.QuestEvents.TryGetValue(key, out var bytes))
        {
            var prior = QuestEventResult.Parser.ParseFrom(bytes);
            if (prior.TargetId != target)
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, "Quest event target conflicts with its receipt."));
            }

            await Archive.SaveAsync(stop);
            return prior;
        }

        var result = new QuestEventResult { EventId = eventId, Source = source.ToString(), TargetId = target };
        if (HasBridgeChapter(config))
        {
            result.ChapterDialogue = AdvanceBridge(source, target, sceneKey);
        }

        foreach (var (id, definition) in config.Quests)
        {
            properties.Quests.TryGetValue(id, out var progress);
            var index = ActiveStep(definition, progress);
            if (index == definition.Steps.Count)
            {
                continue;
            }

            var step = definition.Steps[index];
            if (step.Source == source && step.Target == target)
            {
                result.MatchedSteps.Add(id, index + 1);
            }
        }

        foreach (var (id, number) in result.MatchedSteps)
        {
            var definition = config.Quests[id];
            var index = number - 1;
            if (!properties.Quests.TryGetValue(id, out var progress))
            {
                progress = new SavedQuestProgressState(logic, schema);
                properties.Quests.Add(id, progress);
            }

            if (progress.StepIndex != index)
            {
                progress.StepIndex = index;
                progress.Count = 0;
            }

            progress.Count++;
            if (number == definition.Steps.Count && progress.Count == definition.Steps[index].Required)
            {
                progress.Completed = true;
            }
        }

        // 未命中也保存结果，避免同一旧事件重投时命中后续步骤。
        properties.QuestEvents.Add(key, result.ToByteString());
        await Archive.SaveAsync(stop);
        return result;
    }
}
