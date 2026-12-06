using Microsoft.AspNetCore.Components;
using System.Text.Json.Nodes;

namespace TGame.Client;

public partial class PlayerPanels
{
    private sealed record QuestRow(string Id, string Name, string Objective, int Step, int Total,
        int Count, int Required, bool Completed);

    private IReadOnlyList<QuestRow>? quests;

    [Parameter] public EventCallback<ChapterProgress?> ChapterChanged { get; set; }
    [Parameter] public string VisitVersion { get; set; } = "";
    private string? questVisit;
    private long questGeneration;

    protected override Task OnParametersSetAsync()
    {
        if (questVisit == VisitVersion)
        {
            return Task.CompletedTask;
        }

        // 首次读取随背包一起完成；切场只重读任务，保留已打开的面板。
        questVisit = VisitVersion;
        return RefreshQuestsAsync();
    }

    internal async Task RefreshQuestsAsync()
    {
        try
        {
            await ReadQuestsAsync();
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Net.WebSockets.WebSocketException or GateRejectedException or System.Text.Json.JsonException)
        {
            error = $"读取任务失败（{ex.Message}）";
        }
        StateHasChanged();
    }

    private async Task ReadQuestsAsync()
    {
        var generation = ++questGeneration;
        var report = ChapterChanged;
        var reply = await Main.CallAsync("quests", new(), Stop);
        if (generation != questGeneration || Stop.IsCancellationRequested)
        {
            return;
        }
        if (Wire.Text(reply, "baseId") != Owner)
        {
            throw new InvalidDataException("收到其他角色的任务。");
        }

        var rows = new List<QuestRow>();
        foreach (var quest in reply["quests"]?.AsArray() ?? throw Wire.Missing("quests"))
        {
            var target = Wire.Text(quest, "targetId");
            var name = quest?["targetName"]?.GetValue<string>();
            var objective = Wire.Text(quest, "source") switch
            {
                "Gather" => $"采集 {name ?? ItemName(target) ?? target}",
                "Talk" => $"与 {name ?? target} 交谈",
                "DungeonCleared" => $"通关 {name ?? target}",
                _ => target
            };
            rows.Add(new QuestRow(Wire.Text(quest, "questId"), Wire.Text(quest, "displayName"), objective,
                quest!["stepNumber"]!.GetValue<int>(), quest["totalSteps"]!.GetValue<int>(),
                quest["count"]!.GetValue<int>(), quest["required"]!.GetValue<int>(), quest["completed"]!.GetValue<bool>()));
        }

        quests = rows;
        ChapterProgress? chapter = null;
        if (reply["chapter"] is JsonObject item)
        {
            chapter = new(Wire.Text(item, "objective"), Wire.Text(item, "target"),
                item["lampLit"]?.GetValue<bool>() ?? throw Wire.Missing("lampLit"),
                Wire.Text(item, "world"), Wire.Text(item, "guideSpawn"), Wire.Text(item, "fishSpawn"));
        }
        await report.InvokeAsync(chapter);
    }
}
