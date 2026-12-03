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

    protected internal virtual Task OnInitializeAsync(CancellationToken stop) => Task.CompletedTask;
    protected internal virtual Task OnDestroyAsync(CancellationToken stop) => Task.CompletedTask;
}
