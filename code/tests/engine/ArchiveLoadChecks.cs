using Google.Protobuf;
using Grpc.Core;
using TGame;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;
using TGame.Transport;

internal static class ArchiveLoadChecks
{
    private const string ArchiveId = "9007199254740993";
    private const long Version = 7;

    private sealed class Probe(string id, BaseAttributesState properties, EntityPersistence persistence)
        : PersistentEntity<BaseAttributesState>(id, properties, nameof(Probe), persistence)
    {
        public bool RewardGranted { get; private set; }

        protected internal override Task OnInitializeAsync(CancellationToken stop)
        {
            RewardGranted = true;
            Properties.Score++;
            return Task.CompletedTask;
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();

        var store = new MemoryStore();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var manager = new EntityManager(logic, services.Ids, routers);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var schema = BusinessPropertySchema.Create();
        Probe Factory(string id) => new(id, new BaseAttributesState(logic, schema), persistence);
        Task<Probe> Load(CancellationToken ct) => manager.LoadAsync(ArchiveId, Factory, ct);
        Task<EntityBase?> Find() => logic.InvokeAsync(() => Task.FromResult(manager.Find(ArchiveId)), token);

        async Task CheckHiddenAsync()
        {
            if (await Find() != null || routers.Contains(router, ArchiveId))
            {
                throw new Exception("读档实体在完成登记前已可见。");
            }
        }

        try
        {
            await Load(token);
            throw new Exception("缺失存档应返回 NotFound。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.NotFound)
        {
        }
        await CheckHiddenAsync();

        var record = new ArchiveRecord
        {
            EntityId = ArchiveId,
            EntityType = nameof(Probe),
            SchemaVersion = 1,
            Version = Version,
            Fields =
            {
                [BaseAttributes.ScoreFieldNumber] = ByteString.CopyFromUtf8("41"),
                [BaseAttributes.TitleFieldNumber] = ByteString.CopyFromUtf8("\"存档标题\"")
            }
        };

        foreach (Action<ArchiveRecord> corrupt in new Action<ArchiveRecord>[]
        {
            r => r.EntityType = nameof(ArchiveLoadChecks),
            r => r.EntityId = "3",
            r => r.SchemaVersion++,
            r => r.Version = 0
        })
        {
            var invalid = record.Clone();
            corrupt(invalid);
            store.Read = _ => Task.FromResult(invalid);
            await ExpectFailureAsync<InvalidDataException>(() => Load(token));
            await CheckHiddenAsync();
        }

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<ArchiveRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Read = ct =>
        {
            reading.TrySetResult();
            return releaseRead.Task.WaitAsync(ct);
        };

        using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var interrupted = Load(cancelled.Token);
            await reading.Task.WaitAsync(token);
            cancelled.Cancel();
            await ExpectFailureAsync<OperationCanceledException>(() => interrupted);
            token.ThrowIfCancellationRequested();
            await CheckHiddenAsync();
        }

        reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRouter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        routers.BeforeRegister = (_, ct) =>
        {
            registering.TrySetResult();
            return releaseRouter.Task.WaitAsync(ct);
        };

        var loading = Load(token);
        await reading.Task.WaitAsync(token);
        await ExpectFailureAsync<InvalidOperationException>(() => Load(token));
        await CheckHiddenAsync();
        if (loading.IsCompleted || registering.Task.IsCompleted)
        {
            throw new Exception("存档返回前已完成读档或开始 Router 登记。");
        }

        releaseRead.SetResult(record);
        await registering.Task.WaitAsync(token);
        await CheckHiddenAsync();
        if (loading.IsCompleted)
        {
            throw new Exception("Router 确认前读档已完成。");
        }

        releaseRouter.SetResult();
        var entity = await loading.WaitAsync(token);
        await ExpectFailureAsync<InvalidOperationException>(() => Load(token));
        if (await Find() != entity || entity.Id != ArchiveId || !routers.Contains(router, ArchiveId))
        {
            throw new Exception("Router 确认后未发布原 ID 的读档实体。");
        }

        await logic.InvokeAsync(async () =>
        {
            if (entity.RewardGranted ||
                entity.Properties.Score != 41 ||
                entity.Properties.Title != "存档标题" ||
                entity.Archive.DatabaseVersion != Version ||
                entity.Archive.NeedsSave)
            {
                throw new Exception("读档应恢复原属性和干净版本，并跳过新建奖励。");
            }

            entity.Properties.Score++;
            await entity.SaveAsync(token);
            var write = store.Write;
            if (write is null ||
                write.Full ||
                write.ExpectedVersion != Version ||
                write.Fields.Count != 1 ||
                !write.Fields.TryGetValue(BaseAttributes.ScoreFieldNumber, out var score) ||
                score.ToStringUtf8() != "42" ||
                entity.Archive.DatabaseVersion != Version + 1)
            {
                throw new Exception("恢复后保存应基于存档版本仅写入变更的分数。");
            }
        }, token);
    }

    private static async Task ExpectFailureAsync<T>(Func<Task> call) where T : Exception
    {
        try
        {
            await call();
        }
        catch (T)
        {
            return;
        }

        throw new Exception($"读档应抛出 {typeof(T).Name}。");
    }

    private sealed class MemoryStore : IEntityArchiveStore
    {
        public Func<CancellationToken, Task<ArchiveRecord>> Read { get; set; } =
            _ => throw new RpcException(new Status(StatusCode.NotFound, "存档不存在"));
        public ArchiveWrite? Write { get; private set; }

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop)
        {
            if (request.EntityId != ArchiveId || request.EntityType != nameof(Probe))
            {
                throw new Exception("读取请求未使用指定的存档身份。");
            }

            return Read(stop);
        }

        public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            Write = request.Clone();
            return Task.FromResult(new ArchiveAck { Version = request.ExpectedVersion + 1 });
        }
    }
}
