namespace TGame.Server.Engine;

public sealed partial class EntityManager(LogicThread logicThread, IdGenerator idGenerator, ServerNode serverNode)
{
    // 创建和激活共用一份记录。登记标识在补登记和撤销时保持不变。
    private sealed record ManagedEntity(EntityBase Entity, string RegistrationId)
    {
        internal HashSet<PeerIdentity> ConfirmedRouters { get; } = [];
    }

    private readonly Dictionary<string, ManagedEntity> pendingEntities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ManagedEntity> activeEntities = new(StringComparer.Ordinal);

    public EntityBase? Find(string id)
    {
        logicThread.VerifyAccess();
        return activeEntities.GetValueOrDefault(id)?.Entity;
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

        pendingEntities.Add(id, new ManagedEntity(entity, idGenerator.GenId()));
        return entity;
    }

    // 完成初始化及登记后，才允许业务按 ID 查到该实例。
    internal void Activate(EntityBase entity)
    {
        logicThread.VerifyAccess();
        if (!pendingEntities.TryGetValue(entity.Id, out var pending) || !ReferenceEquals(pending.Entity, entity))
        {
            throw new InvalidOperationException("The entity has no matching creation request.");
        }

        activeEntities.Add(entity.Id, pending);
        pendingEntities.Remove(entity.Id);
    }

    internal void StopCreation(EntityBase entity)
    {
        logicThread.VerifyAccess();
        if (ReferenceEquals(pendingEntities.GetValueOrDefault(entity.Id)?.Entity, entity))
        {
            pendingEntities.Remove(entity.Id);
        }
    }
}
