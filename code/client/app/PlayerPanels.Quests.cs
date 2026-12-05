namespace TGame.Client;

public partial class PlayerPanels
{
    private sealed record QuestRow(string Id, string Name, string Objective, int Step, int Total,
        int Count, int Required, bool Completed);

    private IReadOnlyList<QuestRow>? quests;

    private async Task ReadQuestsAsync()
    {
        var reply = await Main.CallAsync("quests", new(), Stop);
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
                _ => target
            };
            rows.Add(new QuestRow(Wire.Text(quest, "questId"), Wire.Text(quest, "displayName"), objective,
                quest!["stepNumber"]!.GetValue<int>(), quest["totalSteps"]!.GetValue<int>(),
                quest["count"]!.GetValue<int>(), quest["required"]!.GetValue<int>(), quest["completed"]!.GetValue<bool>()));
        }

        quests = rows;
    }
}
