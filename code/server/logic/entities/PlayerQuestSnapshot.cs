using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    // 存档保留最后一次实际推进的步骤；该步达标后等待下一步的首个有效事件。
    private static int ActiveStep(QuestDefinition definition, SavedQuestProgressState? progress)
    {
        if (progress is null)
        {
            return 0;
        }

        if (progress.Completed)
        {
            return definition.Steps.Count;
        }

        var index = progress.StepIndex;
        if (index < 0 || index >= definition.Steps.Count || progress.Count < 0)
        {
            throw new InvalidDataException("Archived quest progress does not match the configured steps.");
        }

        return progress.Count >= definition.Steps[index].Required ? index + 1 : index;
    }

    internal async Task<QuestSnapshot> ReadQuestsAsync(string owner, ServerConfiguration config, CancellationToken stop, string sceneKey)
    {
        RequireOwner(owner);
        stop.ThrowIfCancellationRequested();
        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }

        var snapshot = new QuestSnapshot { BaseId = Id, ArchiveVersion = Archive.DatabaseVersion };
        if (HasBridgeChapter(config))
        {
            snapshot.Chapter = ReadBridge(sceneKey);
        }
        foreach (var (id, definition) in config.Quests)
        {
            properties.Quests.TryGetValue(id, out var progress);
            var index = ActiveStep(definition, progress);
            bool completed = index == definition.Steps.Count;
            if (completed)
            {
                index--;
            }

            var step = definition.Steps[index];
            var count = progress?.StepIndex == index ? progress.Count : 0;
            snapshot.Quests.Add(new QuestProgress
            {
                QuestId = id,
                DisplayName = definition.DisplayName,
                StepNumber = index + 1,
                TotalSteps = definition.Steps.Count,
                Source = step.Source.ToString(),
                TargetId = step.Target,
                TargetName = step.TargetName,
                Count = count,
                Required = step.Required,
                Completed = completed
            });
        }

        return snapshot;
    }
}
