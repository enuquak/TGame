using Google.Protobuf.Reflection;

namespace TGame.Server.Engine;

public abstract partial class PropertyNode
{
    private readonly bool isRoot;
    private readonly Dictionary<int, object> values = [];
    private readonly Dictionary<int, long> persistentChanges = [];
    private long changeVersion;
    private bool frozen;
    private int parentField;
    private PropertyNode? parent;

    protected PropertyNode(LogicThread logic, PropertySchema schema, MessageDescriptor descriptor, bool isRoot)
    {
        Logic = logic;
        Schema = schema;
        Descriptor = descriptor;
        this.isRoot = isRoot;
    }

    protected LogicThread Logic { get; }
    protected PropertySchema Schema { get; }
    public MessageDescriptor Descriptor { get; }

    public long ChangeVersion
    {
        get
        {
            Logic.VerifyAccess();
            return Root.changeVersion;
        }
    }

    public bool HasPersistentChanges
    {
        get
        {
            Logic.VerifyAccess();
            return Root.persistentChanges.Count != 0;
        }
    }

    public bool IsPersistentDirty(int fieldNumber)
    {
        Logic.VerifyAccess();
        return Root.persistentChanges.ContainsKey(fieldNumber);
    }

    protected bool HasField(int number)
    {
        Logic.VerifyAccess();
        return values.TryGetValue(number, out var value) && (value is not PropertyCollection collection || collection.IsPresent);
    }

    internal void VerifyCollectionAccess() => Logic.VerifyAccess();
    internal bool IsFrozen => Root.frozen;

    internal void Freeze()
    {
        Logic.VerifyAccess();
        Root.frozen = true;
    }

    internal void VerifyMutation()
    {
        Logic.VerifyAccess();
        if (IsFrozen)
        {
            throw new InvalidOperationException("Entity properties have been frozen for the final save.");
        }
    }

    protected TrackedList<T> GetList<T>(int number) where T : notnull =>
        GetCollection(number, static (owner, field) => new TrackedList<T>(owner, field));

    protected TrackedMap<TKey, TValue> GetMap<TKey, TValue>(int number) where TKey : notnull where TValue : notnull =>
        GetCollection(number, static (owner, field) => new TrackedMap<TKey, TValue>(owner, field));

    private TCollection GetCollection<TCollection>(int number, Func<PropertyNode, int, TCollection> create)
        where TCollection : PropertyCollection
    {
        Logic.VerifyAccess();
        if (!values.TryGetValue(number, out var stored))
        {
            stored = create(this, number);
            values.Add(number, stored);
        }

        return (TCollection)stored;
    }

    protected T GetScalar<T>(int number, T defaultValue)
    {
        Logic.VerifyAccess();
        return values.TryGetValue(number, out var value) ? (T)value : defaultValue;
    }

    protected void SetScalar<T>(int number, T value) where T : notnull
    {
        VerifyMutation();
        ArgumentNullException.ThrowIfNull(value);
        if (values.TryGetValue(number, out var previous) && EqualityComparer<T>.Default.Equals((T)previous, value))
        {
            return;
        }

        values[number] = value;
        Changed(number);
    }

    protected void ClearField(int number)
    {
        VerifyMutation();
        if (values.Remove(number, out var previous))
        {
            if (previous is PropertyCollection collection)
            {
                bool present = collection.IsPresent;
                collection.Release();
                if (!present)
                {
                    return;
                }
            }

            if (previous is PropertyNode child)
            {
                DetachChild(child);
            }

            Changed(number);
        }
    }

    internal void Changed(int number)
    {
        var root = this;
        var top = number;
        while (root.parent is { } owner)
        {
            top = root.parentField;
            root = owner;
        }

        root.changeVersion = checked(root.changeVersion + 1);
        if (root.isRoot && Labels(number).Persistent)
        {
            root.persistentChanges[top] = root.changeVersion;
        }
    }

    private PropertyNode Root => parent?.Root ?? this;

    private EffectivePropertyLabels Labels(int number)
    {
        var inherited = parent?.Labels(parentField);
        return Schema.ResolveField(inherited, Descriptor.FindFieldByNumber(number));
    }

    protected TNode? GetNode<TNode>(int number) where TNode : PropertyNode
    {
        Logic.VerifyAccess();
        return (TNode?)values.GetValueOrDefault(number);
    }

    protected void SetNode<TNode>(int number, TNode? value) where TNode : PropertyNode
    {
        VerifyMutation();
        var previous = GetNode<TNode>(number);
        if (ReferenceEquals(previous, value))
        {
            return;
        }

        if (value is null)
        {
            ClearField(number);
            return;
        }

        AttachChild(number, value);
        if (previous is not null)
        {
            DetachChild(previous);
        }

        values[number] = value;
        Changed(number);
    }

    internal void AttachChild(int number, PropertyNode child)
    {
        var field = Descriptor.FindFieldByNumber(number);
        if (field.IsMap)
        {
            field = field.MessageType.FindFieldByNumber(2);
        }

        if (field.FieldType != FieldType.Message || field.MessageType != child.Descriptor)
        {
            throw new InvalidOperationException("The child property type does not match the protobuf field.");
        }

        if (child.isRoot ||
            child.parent is not null ||
            child.Logic != Logic ||
            child.Schema != Schema)
        {
            throw new InvalidOperationException("A property node must be detached and share its owner's logic thread and schema.");
        }

        for (PropertyNode? ancestor = this; ancestor is not null; ancestor = ancestor.parent)
        {
            if (ReferenceEquals(ancestor, child))
            {
                throw new InvalidOperationException("A property node cannot contain itself.");
            }
        }

        child.parentField = number;
        child.parent = this;
    }

    internal static void DetachChild(PropertyNode child)
    {
        child.parent = null;
        child.parentField = 0;
    }

    protected virtual PropertyNode NewSnapshotNode() => throw new NotSupportedException(Descriptor.FullName);
    protected virtual PropertyNode NewSnapshotChild(int number) => throw new InvalidDataException($"Unexpected node field {number}.");
    protected virtual PropertyCollection SnapshotCollection(int number) => throw new InvalidDataException($"Unexpected collection field {number}.");

    // staging 已完成整棵树的协议校验，替换期间不会执行业务回调。
    internal void InstallSnapshot(PropertyNode staged)
    {
        VerifyMutation();
        values.EnsureCapacity(staged.values.Count);
        foreach (var value in values.Values)
        {
            if (value is PropertyNode child)
            {
                DetachChild(child);
            }
            else if (value is PropertyCollection collection)
            {
                collection.Release();
            }
        }

        values.Clear();
        foreach (var (number, value) in staged.values)
        {
            if (value is PropertyNode child)
            {
                DetachChild(child);
                AttachChild(number, child);
            }
            else if (value is PropertyCollection collection)
            {
                collection.MoveTo(this);
            }

            values.Add(number, value);
        }

        staged.values.Clear();
        persistentChanges.Clear();
    }
}
