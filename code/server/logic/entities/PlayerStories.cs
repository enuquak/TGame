using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private const int StoryFinished = -1;

    internal async Task<StoryFrame> StoryAsync(GateStory request, SceneAdmission admission, ServerConfiguration config, CancellationToken stop)
    {
        var cursors = properties.StoryCursors;
        if (request.HasKilledSpawn)
        {
            if (request.KilledSceneId != admission.SceneId)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Stale kill receipt."));
            }
            foreach (var (id, story) in config.Stories)
            {
                if (story.Scene == admission.SceneName && story.Target == request.KilledSpawn && !cursors.ContainsKey(id))
                {
                    cursors.Add(id, 0);
                }
            }
        }
        else if (request.Choice is { } choice)
        {
            if (!config.Stories.TryGetValue(choice.StoryId, out var story) ||
                !cursors.TryGetValue(choice.StoryId, out var cursor) ||
                choice.Cursor < 0 ||
                choice.Cursor >= story.Steps.Count ||
                (cursor != StoryFinished && choice.Cursor > cursor))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Invalid story cursor."));
            }

            // 同一游标重复确认只重读当前帧，跳过与最后一步都落同一终态。
            if (cursor == choice.Cursor)
            {
                int next = cursor + 1;
                cursors[choice.StoryId] = choice.Skip || next == story.Steps.Count ? StoryFinished : next;
            }
        }

        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }

        foreach (var (id, story) in config.Stories)
        {
            if (cursors.TryGetValue(id, out var index) && index != StoryFinished)
            {
                if ((uint)index >= story.Steps.Count)
                {
                    throw new InvalidDataException($"Story '{id}' has an incompatible saved cursor.");
                }

                var step = story.Steps[index];
                return new StoryFrame
                {
                    StoryId = id, Cursor = index, Total = story.Steps.Count,
                    Kind = step.Kind, Text = step.Text ?? "", Cue = step.Cue ?? ""
                };
            }
        }

        return new StoryFrame();
    }
}
