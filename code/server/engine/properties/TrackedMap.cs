using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace TGame.Server.Engine;

public sealed class TrackedMap<TKey, TValue> : PropertyCollection, IReadOnlyDictionary<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private readonly Dictionary<TKey, TValue> items = [];

    internal TrackedMap(PropertyNode owner, int number) : base(owner, number)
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

    public IEnumerable<TKey> Keys
    {
        get
        {
            VerifyAccess();
            return new View<TKey>(this, items.Keys);
        }
    }

    public IEnumerable<TValue> Values
    {
        get
        {
            VerifyAccess();
            return new View<TValue>(this, items.Values);
        }
    }

    public TValue this[TKey key]
    {
        get
        {
            VerifyAccess();
            return items[key];
        }
        set
        {
            VerifyMutable();
            ArgumentNullException.ThrowIfNull(value);
            if (items.TryGetValue(key, out var previous))
            {
                if (EqualityComparer<TValue>.Default.Equals(previous, value))
                {
                    return;
                }

                Attach(value);
                items[key] = value;
                Detach(previous);
            }
            else
            {
                Attach(value);
                items.Add(key, value);
            }

            Changed();
        }
    }

    public void Add(TKey key, TValue value)
    {
        VerifyMutable();
        ArgumentNullException.ThrowIfNull(value);
        if (items.ContainsKey(key))
        {
            throw new ArgumentException("The key already exists in this map.", nameof(key));
        }

        Attach(value);
        items.Add(key, value);
        Changed();
    }

    public bool Remove(TKey key)
    {
        VerifyMutable();
        if (!items.Remove(key, out var previous))
        {
            return false;
        }

        Detach(previous);
        Changed();
        return true;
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
        foreach (var value in items.Values)
        {
            Detach(value);
        }

        items.Clear();
    }

    internal override IEnumerable<KeyValuePair<object?, object>> ExportElements() =>
        items.Select(entry => new KeyValuePair<object?, object>(entry.Key, entry.Value));

    internal override void AddRestored(object? key, object value) => Add((TKey)key!, (TValue)value);
    internal override void MakeEmpty() => Clear();

    public bool ContainsKey(TKey key)
    {
        VerifyAccess();
        return items.ContainsKey(key);
    }

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        VerifyAccess();
        return items.TryGetValue(key, out value);
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        VerifyAccess();
        return new Enumerator<KeyValuePair<TKey, TValue>>(this, items.GetEnumerator());
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class View<T>(TrackedMap<TKey, TValue> owner, IEnumerable<T> source) : IEnumerable<T>
    {
        public IEnumerator<T> GetEnumerator()
        {
            owner.VerifyAccess();
            return new Enumerator<T>(owner, source.GetEnumerator());
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Enumerator<T>(TrackedMap<TKey, TValue> owner, IEnumerator<T> inner) : IEnumerator<T>
    {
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
