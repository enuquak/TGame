namespace TGame.Server.Engine;

public abstract class EntityBase
{
    protected EntityBase(string id)
    {
        if (!IdText.IsValid(id))
        {
            throw new ArgumentException("A positive entity ID is required.", nameof(id));
        }

        Id = id;
    }

    public string Id { get; }
}
