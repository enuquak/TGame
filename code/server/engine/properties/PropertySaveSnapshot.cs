using Google.Protobuf;

namespace TGame.Server.Engine;

public sealed class PropertySaveSnapshot
{
    internal PropertySaveSnapshot(PropertyNode root, bool full, PropertySnapshot values, List<int> removed,
        Dictionary<int, long> versions)
    {
        Root = root;
        IsFull = full;
        Values = values;
        Removed = removed.AsReadOnly();
        Versions = versions;
    }

    public bool IsFull { get; }
    public PropertySnapshot Values { get; }
    public IReadOnlyList<int> Removed { get; }
    internal PropertyNode Root { get; }
    internal IReadOnlyDictionary<int, long> Versions { get; }
}

public abstract partial class PropertyNode
{
    public PropertySaveSnapshot CaptureDelta() => CaptureForSave(false);

    public PropertySaveSnapshot CaptureForSave(bool full)
    {
        Logic.VerifyAccess();
        if (!isRoot)
        {
            throw new InvalidOperationException("Entity saves use the root property node.");
        }

        var versions = new Dictionary<int, long>(persistentChanges);
        var removed = new List<int>();
        if (full)
        {
            return new PropertySaveSnapshot(this, true, CaptureFull(), removed, versions);
        }

        var fields = new Dictionary<int, ByteString>(versions.Count);
        foreach (int number in versions.Keys)
        {
            if (TryCaptureField(number, out var bytes))
            {
                fields.Add(number, bytes);
            }
            else
            {
                removed.Add(number);
            }
        }

        return new PropertySaveSnapshot(this, false, new PropertySnapshot(fields), removed, versions);
    }

    public void ConfirmSave(PropertySaveSnapshot snapshot)
    {
        Logic.VerifyAccess();
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!ReferenceEquals(snapshot.Root, this))
        {
            throw new ArgumentException("A save must be confirmed on its originating property root.", nameof(snapshot));
        }

        foreach (var (number, version) in snapshot.Versions)
        {
            if (persistentChanges.TryGetValue(number, out long current) && current == version)
            {
                persistentChanges.Remove(number);
            }
        }
    }
}
