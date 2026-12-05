using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService(LogicThread logic, EntityManager entities, PropertySchema schema,
    EntityPersistence persistence, IdGenerator ids)
{
    public Task<Player> CreateAsync(CancellationToken stop = default) =>
        entities.CreateAsync(CreatePlayer, stop);

    public Task<Player> LoadAsync(string id, CancellationToken stop = default) =>
        entities.LoadAsync(id, CreatePlayer, stop);

    private Player CreatePlayer(string id) => new(id, logic, schema, persistence, ids);
}
