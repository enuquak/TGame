namespace TGame.Server.Engine;

public sealed partial class SceneInstance
{
    private readonly LogicThread logic;
    private readonly Dictionary<string, SceneMember> members = new(StringComparer.Ordinal);

    internal SceneInstance(LogicThread logic, string id, SceneKind kind, SceneSpaceOptions? space = null)
    {
        this.logic = logic;
        Space = space ?? new SceneSpaceOptions();
        Id = id;
        Kind = kind;
        if (kind == SceneKind.World && Space.WorldPartitions != null)
        {
            Partitions = new WorldPartitions(logic, Space);
        }
    }

    private volatile SinglePointBase? entry;
    internal CancellationTokenSource? Opening { get; set; }
    internal TaskCompletionSource<Task>? Closing { get; set; }

    public SinglePointBase? Entry
    {
        get => entry;
        internal set => entry = value;
    }

    public SceneMember? FindMember(string soulId)
    {
        logic.VerifyAccess();
        return members.GetValueOrDefault(soulId);
    }

    internal void AddMember(SceneMember member)
    {
        logic.VerifyAccess();
        if (Entry is null)
        {
            throw new InvalidOperationException("The scene has no open entry.");
        }

        members.Add(member.Id, member);
    }

    internal void RemoveMember(SceneMember member)
    {
        logic.VerifyAccess();
        if (ReferenceEquals(members.GetValueOrDefault(member.Id), member))
        {
            RemoveVisible(member);
            members.Remove(member.Id);
        }
    }

    public IReadOnlyList<SceneMember> VisibleMembers()
    {
        logic.VerifyAccess();
        return members.Values.Where(member => member is ISceneVisible && member.IsVisibleInScene).ToArray();
    }

    public SceneMember[] SnapshotMembers()
    {
        logic.VerifyAccess();
        return members.Values.ToArray();
    }

    public string Id { get; }
    public SceneKind Kind { get; }
    public WorldPartitions? Partitions { get; }
}

public abstract class SceneMember(string id) : EntityBase(id)
{
    // 实体工厂在逻辑线程创建成员，尚未入场时也沿用同一线程约束。
    private readonly Thread owner = Thread.CurrentThread;
    private SceneInstance? scene;

    public SceneInstance? Scene
    {
        get
        {
            VerifyAccess();
            return scene;
        }
    }

    protected internal void MoveTo(SceneInstance? destination)
    {
        VerifyAccess();
        if (ReferenceEquals(destination, scene))
        {
            return;
        }

        // 目标拒绝接收时保留原归属。两端更新之间不让出逻辑线程。
        destination?.AddMember(this);
        scene?.RemoveMember(this);
        scene = destination;
        RefreshVisibility();
    }

    protected internal virtual bool IsVisibleInScene => true;
    public virtual SceneFloor Floor => SceneFloor.Upper;

    protected void RefreshVisibility() => RefreshVisibility(false);

    protected void RefreshVisibility(bool terminal)
    {
        VerifyAccess();
        scene?.RefreshVisible(this, terminal);
    }

    private void VerifyAccess()
    {
        if (Thread.CurrentThread != owner)
        {
            throw new InvalidOperationException("Scene membership requires the owning logic thread.");
        }
    }
}

public sealed class SceneInstances(LogicThread logic, IdGenerator ids, SceneSpaceOptions? space = null)
{
    private readonly Dictionary<string, SceneInstance> instances = new(StringComparer.Ordinal);

    public SceneInstance Create(SceneKind kind)
    {
        logic.VerifyAccess();
        if (kind is not (SceneKind.World or SceneKind.Dungeon))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported scene kind.");
        }

        var instance = new SceneInstance(logic, ids.GenId(), kind, space);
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

        if (instance.Opening is not null ||
            instance.Entry is not null ||
            instance.Closing is not null)
        {
            return false;
        }

        return instances.Remove(instance.Id);
    }
}
