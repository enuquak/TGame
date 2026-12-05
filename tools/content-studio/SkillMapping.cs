using System.Text.Json.Nodes;
using TGame;

static class SkillMapping
{
    public const string Id = "basic_melee";

    public static JsonObject Read(JsonObject space, bool levels)
    {
        var defaults = new SceneSpaceOptions();
        var skill = new JsonObject
        {
            ["attackRange"] = space["attackRange"]?.DeepClone() ?? defaults.AttackRange,
            ["attackIntervalMilliseconds"] = space["attackIntervalMilliseconds"]?.DeepClone() ?? defaults.AttackIntervalMilliseconds
        };
        if (!levels)
        {
            skill["attackDamage"] = space["attackDamage"]?.DeepClone() ?? defaults.AttackDamage;
        }
        return new JsonObject { [Id] = skill };
    }

    public static JsonObject Apply(JsonObject space, JsonObject data, bool levels)
    {
        var expected = Read(space, levels)[Id]!.AsObject();
        if (data.Count != 1 || data[Id] is not JsonObject skill || skill.Count != expected.Count)
        {
            throw new InvalidDataException("普通近战需要完整的 basic_melee 定义。");
        }
        foreach (var (key, before) in expected)
        {
            if (skill[key] is not JsonValue field || !field.TryGetValue<int>(out var value) || value <= 0)
            {
                throw new InvalidDataException($"{key} 须为正整数。");
            }
            if (!JsonNode.DeepEquals(before, field))
            {
                space[key] = value;
            }
        }
        return space;
    }
}
