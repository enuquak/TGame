using System.Text.Json.Serialization;
using TGame.Business;

namespace TGame.Server.Gate;

public sealed record GateWarning(int X, int Y, int Radius, long EndsAt);

public sealed record GateCombat(int Hp, int MaxHp, bool Down,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GateWarning? Warning)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetryToken { get; init; }

    internal static GateCombat? From(ChallengeCombat? state) => state == null ? null : new(
        state.Hp, state.MaxHp, state.Down,
        state.Warning is { } w ? new GateWarning(w.X, w.Y, w.Radius, w.EndsAt) : null) { RetryToken = state.HasRetryToken ? state.RetryToken : null };
}

public sealed partial record GateSnapshot
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GateCombat? Combat { get; init; }
}
