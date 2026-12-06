using TGame.Server.Engine;

internal sealed class PhysicalTimeSource : IServerTimeSource
{
    public Task<long> ReadServerUnixMsAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        return Task.FromResult(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
}
