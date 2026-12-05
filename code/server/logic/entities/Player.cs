using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player : EntityBase, IPersistentEntity, IPlayerPair
{
    public const string ArchiveType = "tgame.player";

    private readonly IdGenerator ids;
    private readonly LogicThread logic;
    private readonly PropertySchema schema;
    private readonly PlayerAttributesState properties;

    public Player(string id, LogicThread logic, PropertySchema schema, EntityPersistence persistence, IdGenerator ids)
        : base(id)
    {
        this.ids = ids;
        this.logic = logic;
        this.schema = schema;
        properties = new PlayerAttributesState(logic, schema);
        Archive = persistence.Open(id, ArchiveType, properties);
    }

    public string BaseId => Id;
    public string SoulId => properties.SoulId;
    public EntityArchiveSession Archive { get; }

    protected override async Task OnInitializeAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        properties.SoulId = ids.GenId();
        properties.Level = 1;
        properties.Experience = 0;
        await Archive.SaveAsync(stop);
    }

    protected override void OnRestored()
    {
        var soulId = SoulId;
        if (!IdText.IsValid(soulId) || soulId == Id)
        {
            throw new InvalidDataException($"Player {Id} has an invalid archived SoulId.");
        }
    }
}
