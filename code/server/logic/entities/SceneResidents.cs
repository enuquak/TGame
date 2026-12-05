using TGame.Server.Engine;

namespace TGame.Server.Logic;

public abstract class SpawnedResident(string id, SceneSpawn spawn) : SceneMember(id)
{
    public SceneSpawn Spawn { get; } = spawn;
    public string Name => Spawn.Name;
    public int X => Spawn.X;
    public int Y => Spawn.Y;
    internal void Attach(SceneInstance scene) => MoveTo(scene);
}

public sealed class SceneNpc(string id, SceneSpawn spawn) : SpawnedResident(id, spawn), ISceneVisible
{
    public string Kind => "npc";
}

public sealed class SceneMonster(string id, SceneSpawn spawn) : SpawnedResident(id, spawn), ISceneVisible
{
    public string Kind => "monster";
}

public sealed class SceneResource(string id, SceneSpawn spawn) : SpawnedResident(id, spawn), ISceneVisible
{
    public string Kind => Spawn.Kind.ToString().ToLowerInvariant();
}

public sealed partial class SceneSinglePoint
{
    private readonly Dictionary<string, Task<SpawnedResident>> residents = new(StringComparer.Ordinal);

    internal async Task InitializeResidentsAsync(SceneDefinition definition, EntityManager entities, CancellationToken stop)
    {
        foreach (var spawn in definition.Spawns)
        {
            stop.ThrowIfCancellationRequested();
            if (!residents.TryGetValue(spawn.Key, out var creation) || creation.IsFaulted || creation.IsCanceled)
            {
                creation = SpawnAsync(spawn, entities, stop);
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
            SpawnKind.Monster => new SceneMonster(id, spawn),
            SpawnKind.Tree or SpawnKind.Grass or SpawnKind.Fish => new SceneResource(id, spawn),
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
