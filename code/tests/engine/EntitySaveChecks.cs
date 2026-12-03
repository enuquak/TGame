using System.Threading.Channels;
using Grpc.Core;
using TGame;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;
using TGame.Transport;

internal static class EntitySaveChecks
{
    private sealed class Probe(string id, BaseAttributesState properties, EntityPersistence persistence)
        : PersistentEntity<BaseAttributesState>(id, properties, nameof(Probe), persistence);

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();

        var store = new ControlledStore(token);
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var manager = new EntityManager(logic, services.Ids, routers);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var schema = BusinessPropertySchema.Create();
        var entity = await manager.CreateAsync(id => new Probe(id, new BaseAttributesState(logic, schema), persistence), token);
        await logic.InvokeAsync(async () =>
        {
            var properties = entity.Properties;
            var archive = ((IPersistentEntity)entity).Archive;
            properties.Score = 10;
            properties.Title = "初始标题";
            var firstSave = entity.SaveAsync(token);
            var first = await store.NextAsync();
            Require(first.Request.EntityId == entity.Id && first.Request.EntityType == nameof(Probe),
                "首次写入应使用已创建实体的身份。");
            Require(first.Request.Full && first.Request.ExpectedVersion == 0 && IdText.IsValid(first.Request.RequestId),
                "首次写入应以有效请求 ID 和版本零发送全量。");
            Require(first.Request.Fields.Count == 2 && first.Request.Fields.ContainsKey(BaseAttributes.TitleFieldNumber),
                "全量应包含全部已设置的持久字段。");
            CheckScore(first.Request, 10);
            Require(archive.IsSaving && archive.DatabaseVersion == 0 && !firstSave.IsCompleted,
                "数据库确认前应保持保存中，首个调用应继续等待。");

            properties.Score = 20;
            var secondSave = entity.SaveAsync(token);
            await Task.Yield();
            Require(!secondSave.IsCompleted && !store.HasWrite, "同一实体的第二次写入应等待首次确认。");
            first.Confirm(1);
            var second = await store.NextAsync();
            await firstSave.WaitAsync(token);
            Require(archive.DatabaseVersion == 1 && properties.HasPersistentChanges && !secondSave.IsCompleted,
                "旧确认应推进数据库版本，并保留等待期间修改的分数。");
            Require(!second.Request.Full && second.Request.ExpectedVersion == 1 && second.Request.Fields.Count == 1,
                "排队的保存应以版本一仅写入修改的字段。");
            Require(IdText.IsValid(second.Request.RequestId) && second.Request.RequestId != first.Request.RequestId,
                "新的差量应取得独立的请求 ID。");
            CheckScore(second.Request, 20);

            second.Reply.SetException(new RpcException(new Status(StatusCode.Unavailable, "模拟确认丢失")));
            try
            {
                await secondSave.WaitAsync(token);
                throw new Exception("数据库错误应传递给保存调用方。");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable)
            {
            }

            Require(!archive.IsSaving && archive.NeedsSave && properties.HasPersistentChanges && archive.DatabaseVersion == 1,
                "失败后应退出保存中状态，保留脏字段及最后确认的版本。");
            properties.Score = 30;
            var retrySave = entity.SaveAsync(token);
            var retry = await store.NextAsync();
            Require(second.Request.Equals(retry.Request), "失败重试必须复用原请求 ID、版本和完整负载。");
            retry.Confirm(2);

            // 重试先确认旧快照，然后采集本次调用前已修改的新分数。
            var latest = await store.NextAsync();
            Require(!latest.Request.Full && latest.Request.ExpectedVersion == 2 && latest.Request.Fields.Count == 1 &&
                latest.Request.RequestId != retry.Request.RequestId, "新分数应使用下一版本和新的差量请求。");
            CheckScore(latest.Request, 30);
            latest.Confirm(3);
            await retrySave.WaitAsync(token);
            Require(!archive.IsSaving && !archive.NeedsSave && !properties.HasPersistentChanges && archive.DatabaseVersion == 3,
                "最新确认应清除持久脏标记并记录版本三。");

            properties.SessionNote = "仅会话";
            await entity.SaveAsync(token).WaitAsync(token);
            Require(!store.HasWrite && archive.DatabaseVersion == 3, "仅修改临时字段应跳过写入并保留版本。");
        }, token);
    }

    private static void CheckScore(ArchiveWrite request, int expected)
    {
        var score = request.Fields[BaseAttributes.ScoreFieldNumber];
        Require(System.Text.Json.JsonSerializer.Deserialize<int>(score.Span) == expected, $"存盘分数应为 {expected}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class PendingWrite(ArchiveWrite request)
    {
        public ArchiveWrite Request { get; } = request.Clone();
        public TaskCompletionSource<ArchiveAck> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Confirm(long version) => Reply.SetResult(new ArchiveAck { Version = version });
    }

    private sealed class ControlledStore(CancellationToken deadline) : IEntityArchiveStore
    {
        private readonly Channel<PendingWrite> writes = Channel.CreateUnbounded<PendingWrite>();
        public bool HasWrite => writes.Reader.TryPeek(out _);
        public ValueTask<PendingWrite> NextAsync() => writes.Reader.ReadAsync(deadline);

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) =>
            throw new InvalidOperationException("主动保存不应读取数据库。");

        public async Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, deadline);
            var write = new PendingWrite(request);
            await writes.Writer.WriteAsync(write, linked.Token);
            return await write.Reply.Task.WaitAsync(linked.Token);
        }
    }
}
