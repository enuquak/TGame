namespace TGame.Server.Engine;

public sealed record RouterMember(PeerIdentity Peer, bool Connected);

public sealed class RouterSnapshot(IReadOnlyList<RouterMember> members)
{
    private readonly TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IReadOnlyList<RouterMember> Members { get; } = Array.AsReadOnly(members.ToArray());
    public Task Changed => changed.Task;

    internal void SignalChange() => changed.TrySetResult();
}

public interface IEntityRouters
{
    RouterSnapshot Snapshot { get; }
    bool IfCurrent(RouterSnapshot snapshot, Action action);
    Task RegisterAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop);
    Task WithdrawAsync(PeerIdentity router, string entityId, string registrationId, CancellationToken stop);
}
