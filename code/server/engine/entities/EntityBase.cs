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
    // 属性已从存档恢复，此时拒绝无效业务数据仍可阻止 Router 登记。
    protected internal virtual void OnRestored()
    {
    }

    protected internal virtual Task OnDestroyAsync(CancellationToken stop) => Task.CompletedTask;
}
