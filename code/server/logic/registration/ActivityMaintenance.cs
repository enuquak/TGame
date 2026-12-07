using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal static class ActivityMaintenance
{
    private const string RetryEvent = "ACTIVITY_STORAGE_RETRY";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    internal static Task RunAsync(MongoAccountStore store, GameLog log, string role, ServerClock clock,
        CancellationToken stop) => RunAsync(store.MaintainPeriodsAsync, log, role, clock, stop);

    internal static async Task RunAsync(Func<CancellationToken, Task> maintain, GameLog log, string role,
        ServerClock clock, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                await maintain(stop);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.FailedPrecondition)
            {
                log.Error(RetryEvent, role, detail: error.Status.Detail);
            }
        } while (await timer.WaitForNextTickAsync(stop));
    }
}
