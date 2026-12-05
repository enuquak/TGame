namespace TGame.Server.Engine;

public sealed class EntityIdInUseException(string id)
    : InvalidOperationException($"Entity {id} already has a live lifecycle in this process.");

public sealed partial class EntityManager(LogicThread logic, IdGenerator ids, IEntityRouters routers)
{
    private readonly Dictionary<string, EntityBase> creating = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EntityBase> active = new(StringComparer.Ordinal);

    public EntityBase? Find(string id)
    {
        logic.VerifyAccess();
        return active.GetValueOrDefault(id);
    }

    internal string[] GetPersistentEntityIds()
    {
        logic.VerifyAccess();
        return active.Values.Where(entity => entity is IPersistentEntity).Select(entity => entity.Id).ToArray();
    }

    internal T BeginCreation<T>(Func<string, T> factory) where T : EntityBase
    {
        logic.VerifyAccess();
        return BeginWithId(ids.GenId(), factory);
    }

    private T BeginWithId<T>(string id, Func<string, T> factory) where T : EntityBase
    {
        logic.VerifyAccess();
        ArgumentNullException.ThrowIfNull(factory);
        if (!IdText.IsValid(id))
        {
            throw new ArgumentException("An entity ID must be a positive decimal ID.", nameof(id));
        }

        if (creating.ContainsKey(id) || active.ContainsKey(id) || handlers.ContainsKey(id))
        {
            throw new EntityIdInUseException(id);
        }

        var entity = factory(id);
        if (entity is null || entity.Id != id)
        {
            throw new InvalidOperationException("The entity factory must retain its assigned ID.");
        }

        creating.Add(id, entity);
        return entity;
    }

    // 完成初始化及登记后，才允许业务按 ID 查到该实例。
    internal void Activate(EntityBase entity)
    {
        logic.VerifyAccess();
        if (!ReferenceEquals(creating.GetValueOrDefault(entity.Id), entity))
        {
            throw new InvalidOperationException("The entity has no matching creation request.");
        }

        active.Add(entity.Id, entity);
        creating.Remove(entity.Id);
    }

    internal void Abort(EntityBase entity)
    {
        logic.VerifyAccess();
        if (ReferenceEquals(creating.GetValueOrDefault(entity.Id), entity))
        {
            creating.Remove(entity.Id);
        }
    }
}
