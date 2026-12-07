using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public abstract class SpawnedResident(string id, SceneSpawn spawn) : SceneMember(id)
{
    public SceneSpawn Spawn { get; } = spawn;
    public override SceneFloor Floor => Spawn.Floor;
    public virtual string Name => Spawn.Name;
    public virtual int X => Spawn.X;
    public virtual int Y => Spawn.Y;
    internal void Attach(SceneInstance scene) => MoveTo(scene);
}

public sealed class SceneNpc(string id, SceneSpawn spawn) : SpawnedResident(id, spawn), ISceneVisible
{
    public string Kind => "npc";
}

public sealed partial class SceneMonster(string id, SceneSpawn spawn, SceneSinglePoint point) : SpawnedResident(id, spawn), ISceneVisible
{
    private SceneSinglePoint Point => Scene?.Entry as SceneSinglePoint ?? point;
    private MonsterStateState State => Point.Properties.Monsters[Spawn.Key];
    private void NotifyDeath(PlayerSoul attacker) => Point.OnMonsterDeath(attacker, this);
    internal int MaxHp => Spawn.Monster?.MaxHp ?? point.Scene.Space.MonsterMaxHp;
    internal int Hp => State.Hp;
    protected override bool IsVisibleInScene => Hp > 0;
    public override int X => State.X;
    public override int Y => State.Y;
    public string Kind => "monster";
}

public sealed class SceneResource(string id, SceneSpawn spawn, SceneSinglePoint point) : SpawnedResident(id, spawn), ISceneVisible
{
    public string Kind => Spawn.Fishing == null ? Spawn.Kind.ToString().ToLowerInvariant() : "fishing";
    public ResourceStockState Stock => (Scene?.Entry as SceneSinglePoint ?? point).Properties.ResourceStocks[Spawn.Key];
    public override string Name => Stock.Remaining > 0
        ? $"{Spawn.Name} · {Stock.Remaining}/{Spawn.Capacity}"
        : $"{Spawn.Name} · 待补充";
}

public sealed partial class SceneSinglePoint
{
    private readonly Dictionary<string, Task<SpawnedResident>> residents = new(StringComparer.Ordinal);

    internal async Task InitializeResidentsAsync(SceneDefinition definition, EntityManager entities, CancellationToken stop)
    {
        if (!Properties.HasDefinitionName)
        {
            Properties.DefinitionName = definition.Name;
        }
        Layout = definition;
        var existing = Scene.SnapshotMembers().OfType<SpawnedResident>().ToDictionary(member => member.Spawn.Key);
        foreach (var spawn in definition.Spawns)
        {
            stop.ThrowIfCancellationRequested();
            if (!residents.TryGetValue(spawn.Key, out var creation) || creation.IsFaulted || creation.IsCanceled)
            {
                creation = existing.TryGetValue(spawn.Key, out var member)
                    ? Task.FromResult(member)
                    : SpawnAsync(spawn, entities, stop);
                residents[spawn.Key] = creation;
            }

            await creation;
        }
    }

    private async Task<SpawnedResident> SpawnAsync(SceneSpawn spawn, EntityManager entities, CancellationToken stop)
    {
        var resident = await entities.CreateAsync<SpawnedResident>(id => spawn.Kind switch
        {
            SpawnKind.Npc => new SceneNpc(id, spawn),
            SpawnKind.Monster => CreateMonster(id, spawn),
            SpawnKind.Rockfall or SpawnKind.MineLadder => new MinePassage(id, spawn),
            _ when spawn.IsResource => CreateResource(id, spawn),
            _ => throw new ArgumentOutOfRangeException(nameof(spawn))
        }, stop);

        try
        {
            stop.ThrowIfCancellationRequested();
            resident.Attach(Scene);
            return resident;
        }
        catch
        {
            await entities.DestroyAsync(resident.Id);
            throw;
        }
    }
}
