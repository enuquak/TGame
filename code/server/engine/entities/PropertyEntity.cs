namespace TGame.Server.Engine;

public abstract class PropertyEntity<TProperties>(string id, TProperties properties) : EntityBase(id)
    where TProperties : PropertyNode
{
    public TProperties Properties { get; } = properties ?? throw new ArgumentNullException(nameof(properties));
}
