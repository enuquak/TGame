using System.Text.Json.Serialization;
using TGame.Business;

namespace TGame.Server.Gate;

public sealed record GateWarning(int X, int Y, int Radius, long EndsAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RemainingMs = null);

public sealed record GateCombat(int Hp, int MaxHp, bool Down,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GateWarning? Warning)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetryToken { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PartyCode { get; init; }
    public int PartySize { get; init; }

    internal static GateCombat? From(ChallengeCombat? state) => state == null ? null : new(
        state.Hp, state.MaxHp, state.Down,
        ReadWarning(state.Warning))
    {
        RetryToken = state.HasRetryToken ? state.RetryToken : null,
        PartyCode = state.HasPartyCode ? state.PartyCode : null,
        PartySize = state.PartySize
    };

    private static GateWarning? ReadWarning(StrikeWarning? warning)
    {
        if (warning is null)
        {
            return null;
        }

        long? remaining = warning.HasRemainingMs ? warning.RemainingMs : null;
        return new GateWarning(warning.X, warning.Y, warning.Radius, warning.EndsAt, remaining);
    }
}

public sealed partial record GateSnapshot
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GateCombat? Combat { get; init; }
}
