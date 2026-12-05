using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal static class ActivityMaintenance
{
    private const string RetryEvent = "ACTIVITY_STORAGE_RETRY";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    internal static async Task RunAsync(MongoAccountStore store, GameLog log, string role, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await store.MaintainPeriodsAsync(stop);
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
            {
                log.Error(RetryEvent, role, detail: error.Status.Detail);
            }
            await Task.Delay(Interval, stop);
        }
    }
}
