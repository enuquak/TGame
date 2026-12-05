using System.Text.Json.Serialization;

namespace TGame.Server.Gate;

public sealed record GateEncounter(int Wave, int TotalWaves, bool Completed, string ChallengeId);

public sealed partial record GateSnapshot
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GateEncounter? Encounter { get; init; }
}
