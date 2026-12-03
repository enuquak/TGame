using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class DBMgrSvrSinglePoint(string id, GameLog log) : ProcessSinglePointBase(id), IEntityNoticeReceiver
{
    public Task ReceiveNoticeAsync(string text, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        log.Info(BaseEntityProtocol.NoticeReceived, nameof(ProcessType.DBMgrSvr), entity: Id, detail: text);
        return Task.CompletedTask;
    }
}
