namespace TGame.Server.Engine;

public sealed partial class EntityManager(LogicThread logicThread, IdGenerator idGenerator)
{
    private readonly Dictionary<string, EntityBase> pendingEntities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EntityBase> activeEntities = new(StringComparer.Ordinal);

    public EntityBase? Find(string id)
    {
        logicThread.VerifyAccess();
        return activeEntities.GetValueOrDefault(id);
    }

    internal T BeginCreation<T>(Func<string, T> factory) where T : EntityBase
    {
        logicThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(factory);
        var id = idGenerator.GenId();
        var entity = factory(id);
        if (entity is null || entity.Id != id)
        {
            throw new InvalidOperationException("The entity factory must retain its assigned ID.");
        }

        pendingEntities.Add(id, entity);
        return entity;
    }

    // 完成初始化及登记后，才允许业务按 ID 查到该实例。
    internal void Activate(EntityBase entity)
    {
        logicThread.VerifyAccess();
        if (!ReferenceEquals(pendingEntities.GetValueOrDefault(entity.Id), entity))
        {
            throw new InvalidOperationException("The entity has no matching creation request.");
        }

        activeEntities.Add(entity.Id, entity);
        pendingEntities.Remove(entity.Id);
    }

    internal void StopCreation(EntityBase entity)
    {
        logicThread.VerifyAccess();
        if (ReferenceEquals(pendingEntities.GetValueOrDefault(entity.Id), entity))
        {
            pendingEntities.Remove(entity.Id);
        }
    }
}
