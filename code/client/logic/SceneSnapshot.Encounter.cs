using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed partial record SceneSnapshot
{
    public string? ChallengeId { get; private init; }
    public bool EncounterCompleted { get; private init; }
    public string? Encounter { get; private init; }

    private static string? ReadEncounter(JsonObject data)
    {
        if (data["encounter"] is not JsonObject progress)
        {
            return null;
        }
        var wave = progress["wave"]?.GetValue<int>() ?? throw Wire.Missing("wave");
        var total = progress["totalWaves"]?.GetValue<int>() ?? throw Wire.Missing("totalWaves");
        var completed = progress["completed"]?.GetValue<bool>() ?? throw Wire.Missing("completed");
        if (wave < 1 || wave > total || completed && wave != total)
        {
            throw Wire.Missing("encounter");
        }
        return completed ? $"已通关 · {total}/{total} 波" : $"第 {wave}/{total} 波";
    }
}
