using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record HeavyWarning(int X, int Y, int Radius, long EndsAt);
public sealed record WaveCombat(int Hp, int MaxHp, bool Down, string? RetryToken, HeavyWarning? Warning);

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
            warning = new HeavyWarning(area["x"]?.GetValue<int>() ?? throw Wire.Missing("x"),
                area["y"]?.GetValue<int>() ?? throw Wire.Missing("y"),
                area["radius"]?.GetValue<int>() ?? throw Wire.Missing("radius"),
                area["endsAt"]?.GetValue<long>() ?? throw Wire.Missing("endsAt"));
            if (warning.Radius <= 0 || warning.EndsAt <= 0)
            {
                throw new InvalidDataException("重击预警回执无效。");
            }
        }
        return new WaveCombat(hp, maxHp, down, token, warning);
    }
}
