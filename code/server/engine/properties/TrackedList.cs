using System.Collections;

namespace TGame.Server.Engine;

public sealed class TrackedList<T> : PropertyCollection, IList<T>, IReadOnlyList<T> where T : notnull
{
    private readonly List<T> items = [];

    internal TrackedList(PropertyNode owner, int number) : base(owner, number)
    {
    }

    public int Count
    {
        get
        {
            VerifyAccess();
            return items.Count;
        }
    }

    public bool IsReadOnly
    {
        get
        {
            VerifyAccess();
            return false;
        }
    }

    public T this[int index]
    {
        get
        {
            VerifyAccess();
            return items[index];
        }
        set
        {
            VerifyMutable();
            ArgumentNullException.ThrowIfNull(value);
            var previous = items[index];
            if (EqualityComparer<T>.Default.Equals(previous, value))
            {
                return;
            }

            Attach(value);
            items[index] = value;
            Detach(previous);
            Changed();
        }
    }

    public void Add(T item)
    {
        VerifyMutable();
        ArgumentNullException.ThrowIfNull(item);
        Attach(item);
        items.Add(item);
        Changed();
    }

    public void Insert(int index, T item)
    {
        VerifyMutable();
        ArgumentNullException.ThrowIfNull(item);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, items.Count);

        Attach(item);
        items.Insert(index, item);
        Changed();
    }

    public bool Remove(T item)
    {
        VerifyMutable();
        ArgumentNullException.ThrowIfNull(item);
        var index = items.IndexOf(item);
        if (index < 0)
        {
            return false;
        }

        RemoveItemAt(index);
        return true;
    }

    public void RemoveAt(int index)
    {
        VerifyMutable();
        RemoveItemAt(index);
    }

    private void RemoveItemAt(int index)
    {
        var previous = items[index];
        items.RemoveAt(index);
        Detach(previous);
        Changed();
    }

    public void Clear()
    {
        VerifyMutable();
        if (items.Count == 0 && IsPresent)
        {
            return;
        }

        ReleaseItems();
        Changed();
    }

    protected override void ReleaseItems()
    {
        foreach (var item in items)
        {
            Detach(item);
        }

        items.Clear();
    }

    internal override IEnumerable<KeyValuePair<object?, object>> ExportElements() =>
        items.Select(item => new KeyValuePair<object?, object>(null, item));

    internal override void AddRestored(object? key, object value) => Add((T)value);
    internal override void MakeEmpty() => Clear();

    public int IndexOf(T item)
    {
        VerifyAccess();
        return items.IndexOf(item);
    }

    public bool Contains(T item) => IndexOf(item) >= 0;

    public void CopyTo(T[] array, int arrayIndex)
    {
        VerifyAccess();
        items.CopyTo(array, arrayIndex);
    }

    public IEnumerator<T> GetEnumerator()
    {
        VerifyAccess();
        return new Enumerator(this);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class Enumerator(TrackedList<T> owner) : IEnumerator<T>
    {
        private readonly IEnumerator<T> inner = owner.items.GetEnumerator();

        public T Current
        {
            get
            {
                owner.VerifyAccess();
                return inner.Current;
            }
        }

        object IEnumerator.Current
        {
            get
            {
                owner.VerifyAccess();
                return ((IEnumerator)inner).Current;
            }
        }

        public bool MoveNext()
        {
            owner.VerifyAccess();
            return inner.MoveNext();
        }

        public void Reset()
        {
            owner.VerifyAccess();
            inner.Reset();
        }

        public void Dispose() => inner.Dispose();
    }
}
