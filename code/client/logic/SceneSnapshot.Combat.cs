using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record HeavyWarning(int X, int Y, int Radius, long EndsAt, long RemainingMs)
{
    private readonly long receivedAt = Environment.TickCount64;
    public double SecondsLeft => Math.Max(0, RemainingMs - (Environment.TickCount64 - receivedAt)) / 1000.0;
}
public sealed record WaveCombat(int Hp, int MaxHp, bool Down, string? RetryToken, HeavyWarning? Warning,
    string? PartyCode = null, int PartySize = 0);

public sealed partial record SceneSnapshot
{
    public WaveCombat? Combat { get; private init; }

    private static WaveCombat? ReadCombat(JsonNode? node)
    {
        if (node == null)
        {
            return null;
        }

        int hp = node["hp"]?.GetValue<int>() ?? throw Wire.Missing("hp");
        int maxHp = node["maxHp"]?.GetValue<int>() ?? throw Wire.Missing("maxHp");
        bool down = node["down"]?.GetValue<bool>() ?? throw Wire.Missing("down");
        var token = node["retryToken"]?.GetValue<string>();
        if (maxHp <= 0 || hp < 0 || hp > maxHp || down != (hp == 0))
        {
            throw new InvalidDataException("挑战生命回执无效。");
        }

        HeavyWarning? warning = null;
        if (node["warning"] is { } area)
        {
            long endsAt = area["endsAt"]?.GetValue<long>() ?? throw Wire.Missing("endsAt");
            // 旧场景回执仅有绝对截止点。
            long remaining = area["remainingMs"]?.GetValue<long>() ?? Math.Max(0, endsAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            warning = new HeavyWarning(area["x"]?.GetValue<int>() ?? throw Wire.Missing("x"),
                area["y"]?.GetValue<int>() ?? throw Wire.Missing("y"),
                area["radius"]?.GetValue<int>() ?? throw Wire.Missing("radius"),
                endsAt, remaining);
            if (warning.Radius <= 0 || endsAt <= 0 || remaining < 0)
            {
                throw new InvalidDataException("重击预警回执无效。");
            }
        }
        return new WaveCombat(hp, maxHp, down, token, warning,
            node["partyCode"]?.GetValue<string>(), node["partySize"]?.GetValue<int>() ?? 0);
    }
}
