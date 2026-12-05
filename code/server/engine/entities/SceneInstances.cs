namespace TGame.Server.Engine;

public sealed class SceneInstance
{
    internal SceneInstance(string id, SceneKind kind)
    {
        Id = id;
        Kind = kind;
    }

    public string Id { get; }
    public SceneKind Kind { get; }
}

public sealed class SceneInstances(LogicThread logic, IdGenerator ids)
{
    private readonly Dictionary<string, SceneInstance> instances = new(StringComparer.Ordinal);

    public SceneInstance Create(SceneKind kind)
    {
        logic.VerifyAccess();
        if (kind is not (SceneKind.World or SceneKind.Dungeon))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported scene kind.");
        }

        var instance = new SceneInstance(ids.GenId(), kind);
        instances.Add(instance.Id, instance);
        return instance;
    }

    public SceneInstance? Find(string id)
    {
        logic.VerifyAccess();
        return instances.GetValueOrDefault(id);
    }

    public bool Close(SceneInstance instance)
    {
        logic.VerifyAccess();
        ArgumentNullException.ThrowIfNull(instance);
        if (!ReferenceEquals(instances.GetValueOrDefault(instance.Id), instance))
        {
            return false;
        }

        return instances.Remove(instance.Id);
    }
}
