using System.Text.Json.Nodes;

namespace TGame.Client;

public partial class SceneView
{
    private sealed record Story(string Id, int Cursor, int Total, string Kind, string Caption);

    private Story? story;
    private long performanceGeneration;
    private bool choosing;
    private string? storyError;

    private void ClearPerformance()
    {
        performanceGeneration++;
        poses.Clear();
        story = null;
        storyError = null;
    }

    private async Task ReadStoryAsync(Admission entry, Story? displayed = null, bool skip = false)
    {
        var channel = scene!;
        long generation = performanceGeneration;
        try
        {
            var frame = displayed is null
                ? await channel.CallAsync("story", new(), lifetime.Token)
                : await channel.CallAsync("storyChoice", new JsonObject
                {
                    ["version"] = entry.Version, ["storyId"] = displayed.Id,
                    ["cursor"] = displayed.Cursor, ["skip"] = skip
                }, lifetime.Token);
            if (entry != activeEntry ||
                channel != scene ||
                generation != performanceGeneration ||
                lifetime.IsCancellationRequested)
            {
                return;
            }

            storyError = null;
            var id = frame["storyId"]?.GetValue<string>() ?? throw Wire.Missing("storyId");
            if (id.Length == 0)
            {
                story = null;
                return;
            }

            var kind = Wire.Text(frame, "kind");
            var caption = kind switch
            {
                "text" => Wire.Text(frame, "text"),
                "cue" when Wire.Text(frame, "cue") == "spotlight" => "一束光照亮了战场。",
                _ => throw Wire.Missing("kind")
            };
            story = new Story(id, frame["cursor"]!.GetValue<int>(), frame["total"]!.GetValue<int>(), kind, caption);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            if (channel == scene && entry == activeEntry && generation == performanceGeneration && !lifetime.IsCancellationRequested)
            {
                storyError = $"剧情进度待确认（{ex.Message}）。";
            }
        }
    }

    private async Task ChooseAsync(Admission entry, Story? displayed, bool skip, bool refresh = false)
    {
        if (choosing || acting || !CanTravel || entry != activeEntry || displayed != story)
        {
            return;
        }

        choosing = true;
        try
        {
            await ReadStoryAsync(entry, refresh ? null : displayed, skip);
        }
        finally
        {
            choosing = false;
        }
    }

}
