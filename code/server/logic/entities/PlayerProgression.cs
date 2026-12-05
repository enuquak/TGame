using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    // 旧档缺少等级字段；读取旧角色不会触发写回。
    internal int Level => properties.HasLevel ? properties.Level : 1;
    internal int Experience => properties.Experience;

    internal PlayerCombatStats CombatStats(ServerConfiguration config) =>
        new() { Level = Level, BaseAttack = RequireLevel(config).BaseAttack };

    private LevelDefinition RequireLevel(ServerConfiguration config)
    {
        if (!config.Levels.TryGetValue(Level, out var row) || Experience < 0)
        {
            throw new InvalidDataException($"Player {Id} has invalid progression for the loaded level table.");
        }

        return row;
    }

    private void RewardHarvest(long quantity, ServerConfiguration config)
    {
        RequireLevel(config);
        int level = Level;
        // 奖励为正的 Int64，加上档内经验后用 UInt64 容纳总和。
        ulong experience = (ulong)Experience + (ulong)quantity;
        while (level < config.Levels.Count)
        {
            uint threshold = (uint)config.Levels[level].RequiredExperience;
            if (experience < threshold)
            {
                break;
            }

            experience -= threshold;
            level++;
        }

        properties.Level = level;
        properties.Experience = level == config.Levels.Count ? 0 : (int)experience;
    }
}
