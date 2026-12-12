using System.IO;

namespace TGame;

public sealed class SceneSpaceOptions
{
    public int ChallengeRetentionSeconds { get; init; } = 120;
    public int ChallengePlayerMaxHp { get; init; } = 100;
    public int PartyLimit { get; init; } = 1;
    public WorldPartitionOptions? WorldPartitions { get; init; }

    public int VisibleRadius { get; init; } = 12;

    public int InteractionRadius { get; init; } = 2;
    public int HistoryCapacity { get; init; } = 128;

    public int HalfExtent { get; init; } = 100;
    public int StepSize { get; init; } = 1;
    public int MoveIntervalMilliseconds { get; init; } = 100;

    public int MonsterMaxHp { get; init; } = 12;
    public int AttackDamage { get; init; } = 4;
    // 每个 SceneSvr 可接收的远端 World 块数；0 表示拒绝接管。
    public int WorldHostCapacity { get; init; } = 8;
    public int AttackRange { get; init; } = 2;
    public int AttackIntervalMilliseconds { get; init; } = 600;

    public int PathSearchCells { get; init; } = 512;
    public int MonsterTickMilliseconds { get; init; } = 500;
    public int MonsterSenseRadius { get; init; } = 8;

    internal void Validate()
    {
        if (ChallengeRetentionSeconds < 1)
        {
            throw new InvalidDataException("challengeRetentionSeconds must be positive.");
        }
        if (ChallengePlayerMaxHp < 1)
        {
            throw new InvalidDataException("challengePlayerMaxHp must be positive.");
        }

        if (PartyLimit < 1)
        {
            throw new InvalidDataException("partyLimit must include the leader.");
        }

        WorldPartitions?.Validate();

        if (MonsterMaxHp <= 0 || AttackDamage <= 0)
        {
            throw new InvalidDataException("Monster HP and attack damage must be positive.");
        }

        if (AttackRange <= 0 || AttackIntervalMilliseconds <= 0)
        {
            throw new InvalidDataException("Invalid melee range or interval.");
        }

        if (MonsterTickMilliseconds <= 0 || MonsterSenseRadius < 0 || PathSearchCells <= 0)
        {
            throw new InvalidDataException("Invalid monster tick interval or sense radius.");
        }

        if (WorldHostCapacity < 0)
        {
            throw new InvalidDataException("World host capacity cannot be negative.");
        }

        if (StepSize <= 0 ||
            HalfExtent < StepSize ||
            StepSize > VisibleRadius ||
            MoveIntervalMilliseconds <= 0)
        {
            throw new InvalidDataException("sceneSpace requires a positive movement interval and a step within the map and visible radius.");
        }

        if (InteractionRadius <= 0)
        {
            throw new InvalidDataException("sceneSpace.interactionRadius must be positive.");
        }

        if (HistoryCapacity <= 0)
        {
            throw new InvalidDataException("sceneSpace.historyCapacity must be positive.");
        }

        if (VisibleRadius <= 0)
        {
            throw new InvalidDataException("sceneSpace.visibleRadius must be positive.");
        }
    }
}
