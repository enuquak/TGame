namespace TGame.Server.Engine;

public abstract class PropertyCollection
{
    private bool present;
    private bool attached = true;
    private PropertyNode owner;
    private readonly int number;

    internal PropertyCollection(PropertyNode owner, int number)
    {
        this.owner = owner;
        this.number = number;
    }

    public bool IsPresent
    {
        get
        {
            VerifyAccess();
            return present;
        }
    }

    protected void VerifyAccess()
    {
        owner.VerifyCollectionAccess();
        if (!attached)
        {
            throw new InvalidOperationException("This collection is no longer attached to its property.");
        }
    }

    protected void VerifyMutable()
    {
        VerifyAccess();
        owner.VerifyMutation();
    }

    protected void Attach(object item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is PropertyNode child)
        {
            owner.AttachChild(number, child);
        }
    }

    protected void Detach(object item)
    {
        if (item is PropertyNode child)
        {
            PropertyNode.DetachChild(child);
        }
    }

    protected void Changed()
    {
        present = true;
        owner.Changed(number);
    }

    internal void Release()
    {
        ReleaseItems();
        attached = false;
    }

    protected abstract void ReleaseItems();

    internal abstract IEnumerable<KeyValuePair<object?, object>> ExportElements();
    internal abstract void AddRestored(object? key, object value);
    internal abstract void MakeEmpty();

    internal void MoveTo(PropertyNode target)
    {
        foreach (var entry in ExportElements())
        {
            if (entry.Value is PropertyNode child)
            {
                PropertyNode.DetachChild(child);
                target.AttachChild(number, child);
            }
        }

        owner = target;
    }
}
