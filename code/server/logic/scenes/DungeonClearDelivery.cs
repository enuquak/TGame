using System.Threading.Channels;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 投递生命周期属于 Scene 宿主，退出或回收单个挑战不会丢掉待确认消息。
internal sealed class DungeonClearDelivery(IEntityCalls routes)
{
    private readonly Channel<ConfirmedDungeonCleared> queue = Channel.CreateUnbounded<ConfirmedDungeonCleared>();
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);

    internal void Enqueue(ConfirmedDungeonCleared fact) => queue.Writer.TryWrite(fact);

    internal async Task RunAsync(CancellationToken stop)
    {
        var pending = new Dictionary<(string, string), ConfirmedDungeonCleared>();
        while (!stop.IsCancellationRequested)
        {
            if (pending.Count == 0)
            {
                await queue.Reader.WaitToReadAsync(stop);
            }
            while (queue.Reader.TryRead(out var fact))
            {
                pending[(fact.BaseId, fact.EventId)] = fact;
            }
            foreach (var (key, request) in pending.ToArray())
            {
                try
                {
                    var reply = await routes.CallAsync<QuestEventResult>(request.BaseId, request, stop);
                    if (reply.EventId != request.EventId || reply.TargetId != request.DungeonKey ||
                        reply.Source != nameof(QuestEventSource.DungeonCleared))
                    {
                        throw new InvalidDataException("Dungeon clear receipt mismatch.");
                    }
                    pending.Remove(key);
                }
                catch (RpcException ex) when (ex.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.NotFound)
                {
                    // 玩家可能正在重登或迁移。Base 持久回执可安全处理应答丢失后的重投。
                }
            }
            if (pending.Count > 0)
            {
                await Task.Delay(Retry, stop);
            }
        }
    }
}
