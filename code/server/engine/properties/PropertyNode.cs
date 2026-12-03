using Google.Protobuf.Reflection;

namespace TGame.Server.Engine;

public abstract partial class PropertyNode
{
    private readonly bool isRoot;
    private readonly Dictionary<int, object> values = [];
    private readonly Dictionary<int, long> persistentChanges = [];
    private long changeVersion;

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
            return changeVersion;
        }
    }

    public bool HasPersistentChanges
    {
        get
        {
            Logic.VerifyAccess();
            return persistentChanges.Count != 0;
        }
    }

    public bool IsPersistentDirty(int fieldNumber)
    {
        Logic.VerifyAccess();
        return persistentChanges.ContainsKey(fieldNumber);
    }

    protected bool HasField(int number)
    {
        Logic.VerifyAccess();
        return values.ContainsKey(number);
    }

    protected T GetScalar<T>(int number, T defaultValue)
    {
        Logic.VerifyAccess();
        return values.TryGetValue(number, out var value) ? (T)value : defaultValue;
    }

    protected void SetScalar<T>(int number, T value) where T : notnull
    {
        Logic.VerifyAccess();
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
        Logic.VerifyAccess();
        if (values.Remove(number))
        {
            Changed(number);
        }
    }

    private void Changed(int number)
    {
        changeVersion = checked(changeVersion + 1);
        if (isRoot && Schema.Resolve(Descriptor, number).Persistent)
        {
            persistentChanges[number] = changeVersion;
        }
    }
}
