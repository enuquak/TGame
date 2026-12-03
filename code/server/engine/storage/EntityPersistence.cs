namespace TGame.Server.Engine;

public sealed class EntityPersistence(LogicThread logic, IdGenerator ids, IEntityArchiveStore store)
{
    public EntityArchiveSession Open(string id, string entityType, PropertyNode properties)
    {
        if (!IdText.IsValid(id))
        {
            throw new ArgumentException("Invalid persistent entity ID.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentNullException.ThrowIfNull(properties);
        return new EntityArchiveSession(logic, ids, store, id, entityType, properties);
    }
}

public interface IPersistentEntity
{
    EntityArchiveSession Archive { get; }
}

public abstract class PersistentEntity<TProperties> : PropertyEntity<TProperties>, IPersistentEntity
    where TProperties : PropertyNode
{
    protected PersistentEntity(string id, TProperties properties, string entityType, EntityPersistence persistence)
        : base(id, properties)
    {
        Archive = persistence.Open(id, entityType, properties);
    }

    public EntityArchiveSession Archive { get; }
    public Task SaveAsync(CancellationToken stop = default) => Archive.SaveAsync(stop);
}
