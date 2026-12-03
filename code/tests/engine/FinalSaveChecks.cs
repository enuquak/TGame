using System.Threading.Channels;
using Grpc.Core;
using TGame;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;
using TGame.Transport;

internal static class FinalSaveChecks
{
    private const long InitialScore = 10;
    private const long FinalScore = 20;

    private sealed class Probe(string id, BaseAttributesState properties, EntityPersistence persistence)
        : PersistentEntity<BaseAttributesState>(id, properties, nameof(Probe), persistence)
    {
        public int CallbackCount { get; private set; }
        public TaskCompletionSource CallbackFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected internal override Task OnDestroyAsync(CancellationToken stop)
        {
            CallbackCount++;
            Properties.Score = FinalScore;
            CallbackFinished.TrySetResult();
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

        var peer = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(peer, true));
        var manager = new EntityManager(logic, services.Ids, routers);
        var schema = BusinessPropertySchema.Create();
        await logic.InvokeAsync(() => CheckAsync(true), token).WaitAsync(token);
        await logic.InvokeAsync(() => CheckAsync(false), token).WaitAsync(token);
        await CheckHostStopAsync();

        async Task CheckHostStopAsync()
        {
            var store = new ControlledStore(token);
            var persistence = new EntityPersistence(logic, services.Ids, store);
            var entity = await manager.CreateAsync(id => new Probe(id, new BaseAttributesState(logic, schema), persistence), token);
            using var lifetime = new CancellationTokenSource();
            var options = new EntityStorageOptions { FinalRetryMilliseconds = 1 };
            var drain = manager.DrainPersistentOnStopAsync(options, new ServerProcess(ProcessType.BaseSvr, 1), services.Log, lifetime.Token);
            var stopped = logic.StopAsync();
            lifetime.Cancel();

            var first = await store.NextAsync();
            first.Complete(Outcome.LoseAck);
            var replay = await store.NextAsync();
            var exitedBeforeAck = stopped.IsCompleted || drain.IsCompleted;
            replay.Complete(Outcome.Confirm);
            await Task.WhenAll(drain, stopped).WaitAsync(token);

            var record = await store.ReadAsync(new ArchiveRead { EntityId = entity.Id, EntityType = nameof(Probe) }, token);
            Require(!exitedBeforeAck && first.Request.Equals(replay.Request) && replay.Token == CancellationToken.None,
                "逻辑线程应关门后按原请求重试，收到最终确认前保持运行。");
            Require(record.Version == 1 && entity.CallbackCount == 1 && !routers.Contains(peer, entity.Id),
                "停机重试应只执行一次销毁、只写入一个版本并撤销归属。");
        }

        async Task CheckAsync(bool saveBeforeDestroy)
        {
            var store = new ControlledStore(token);
            var persistence = new EntityPersistence(logic, services.Ids, store);
            var entity = await manager.CreateAsync(id => new Probe(id, new BaseAttributesState(logic, schema), persistence), token);
            var props = entity.Properties;
            var tags = props.Tags;
            var counters = props.Counters;
            var details = new AttributeDetailsState(logic, schema) { Rank = 1 };
            props.Details = details;
            props.Score = InitialScore;
            tags.Add("初始");
            counters.Add("次数", 1);

            Task priorSave = Task.CompletedTask;
            PendingWrite? prior = null;
            if (saveBeforeDestroy)
            {
                priorSave = entity.SaveAsync(token);
                prior = await store.NextAsync();
                Require(prior.Request.Full && prior.Request.ExpectedVersion == 0, "前序保存应从全量版本零开始。");
            }

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var destroy = manager.DestroyAsync(entity.Id, caller.Token);
            Require(manager.Find(entity.Id) is null, "发起销毁后仍能找到实体。");
            await ExpectStatusAsync(StatusCode.Unavailable, manager.RunHandlerAsync(entity,
                _ => throw new Exception("关闭后仍执行了实体处理函数。"), token), token);
            var joined = manager.DestroyAsync(entity.Id, token);
            await entity.CallbackFinished.Task.WaitAsync(token);
            Require(props.Score == FinalScore && !joined.IsCompleted, "销毁回调应能写入最后值，等待者应等待最终确认。");
            CheckFrozen();

            if (prior is not null)
            {
                Require(!store.HasWrite, "前序保存尚未确认时最终写已进入存储。");
                prior.Complete(Outcome.Confirm);
                await priorSave.WaitAsync(token);
            }

            var final = await store.NextAsync();
            long baseVersion = saveBeforeDestroy ? 1 : 0;
            Require(final.Token == CancellationToken.None && final.Request.ExpectedVersion == baseVersion,
                "最终写应使用独立清理令牌和最后确认的版本。");
            Require(final.Request.Full == !saveBeforeDestroy, "最终写的全量或差量模式与已有存档不符。");
            if (saveBeforeDestroy)
            {
                Require(final.Request.Fields.Count == 1 && final.Request.Fields.ContainsKey(BaseAttributes.ScoreFieldNumber),
                    "前序保存确认后，最终差量应仅包含回调修改的分数。");
            }

            Require(!destroy.IsCompleted && !joined.IsCompleted, "存储返回前销毁等待者已完成。");
            final.Complete(saveBeforeDestroy ? Outcome.LoseAck : Outcome.FailBeforeWrite);
            await ExpectStatusAsync(StatusCode.Unavailable, destroy, token);
            await ExpectStatusAsync(StatusCode.Unavailable, joined, token);
            Require(manager.Find(entity.Id) is null && entity.Archive.DatabaseVersion == baseVersion,
                "最终保存失败后实体又可调用，或本地版本已提前推进。");
            CheckFrozen();

            var retry = manager.DestroyAsync(entity.Id, token);
            var retryJoin = manager.DestroyAsync(entity.Id, token);
            var replay = await store.NextAsync();
            Require(!retry.IsCompleted && !retryJoin.IsCompleted && !store.HasWrite, "并发重试应共同等待一个最终写。");
            Require(replay.Token == CancellationToken.None && final.Request.Equals(replay.Request),
                "重试应使用独立令牌并重放相同的请求 ID、版本和冻结快照。");
            replay.Complete(Outcome.Confirm);
            await Task.WhenAll(retry, retryJoin).WaitAsync(token);
            Require(entity.CallbackCount == 1 && !store.HasWrite && !routers.Contains(peer, entity.Id),
                "销毁完成时应只执行一次回调、无额外写入且已撤销路由。");
            CheckFrozen();

            var record = await store.ReadAsync(new ArchiveRead { EntityId = entity.Id, EntityType = nameof(Probe) }, token);
            var restored = new BaseAttributesState(logic, schema);
            restored.RestoreFull(new PropertySnapshot(record.Fields));
            Require(record.Version == baseVersion + 1 && entity.Archive.DatabaseVersion == record.Version,
                "最终保存应仅生效一次，销毁成功时本地与存储版本应一致。");
            Require(restored.Score == FinalScore && restored.Details?.Rank == 1 &&
                restored.Tags.SequenceEqual(["初始"]) && restored.Counters["次数"] == 1,
                "原身份的存档应保留未变字段和回调写入的最后分数。");

            void CheckFrozen()
            {
                var version = props.ChangeVersion;
                ExpectFrozen(() => props.Score++);
                ExpectFrozen(() => details.Rank++);
                ExpectFrozen(() => tags.Add("额外"));
                ExpectFrozen(() => counters["次数"]++);
                Require(props.ChangeVersion == version && props.Score == FinalScore && details.Rank == 1 &&
                    tags.SequenceEqual(["初始"]) && counters["次数"] == 1, "拒绝修改后旧引用的数据或版本发生了变化。");
            }
        }
    }

    private static void ExpectFrozen(Action change)
    {
        try
        {
            change();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new Exception("冻结后仍允许通过旧引用修改属性。");
    }

    private static async Task ExpectStatusAsync(StatusCode status, Task work, CancellationToken stop)
    {
        try
        {
            await work.WaitAsync(stop);
        }
        catch (RpcException error) when (error.StatusCode == status)
        {
            return;
        }

        throw new Exception($"调用应返回 {status}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private enum Outcome { Confirm, LoseAck, FailBeforeWrite }

    private sealed record PendingWrite(ArchiveWrite Request, CancellationToken Token)
    {
        internal TaskCompletionSource<Outcome> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Complete(Outcome outcome) => Reply.SetResult(outcome);
    }

    private sealed class ControlledStore(CancellationToken deadline) : IEntityArchiveStore
    {
        private readonly Channel<PendingWrite> writes = Channel.CreateUnbounded<PendingWrite>();
        private ArchiveWrite? lastWrite;
        private ArchiveRecord? record;

        internal bool HasWrite => writes.Reader.TryPeek(out _);
        internal ValueTask<PendingWrite> NextAsync() => writes.Reader.ReadAsync(deadline);

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop)
        {
            Require(record != null && record.EntityId == request.EntityId && record.EntityType == request.EntityType,
                "未能按原实体身份读取最终存档。");
            return Task.FromResult(record!.Clone());
        }

        public async Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            var write = new PendingWrite(request.Clone(), stop);
            await writes.Writer.WriteAsync(write, deadline);
            var outcome = await write.Reply.Task.WaitAsync(deadline);
            stop.ThrowIfCancellationRequested();
            if (outcome == Outcome.FailBeforeWrite)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟写入前故障"));
            }

            if (lastWrite?.RequestId == request.RequestId)
            {
                Require(lastWrite.Equals(request), "重复请求 ID 携带了不同的内容。");
            }
            else
            {
                Require(request.ExpectedVersion == (record?.Version ?? 0), "写入版本冲突。");
                record ??= new ArchiveRecord { EntityId = request.EntityId, EntityType = request.EntityType };
                if (request.Full)
                {
                    record.Fields.Clear();
                }

                foreach (var number in request.Removed)
                {
                    record.Fields.Remove(number);
                }

                foreach (var (number, value) in request.Fields)
                {
                    record.Fields[number] = value;
                }

                record.Version++;
                record.SchemaVersion = request.SchemaVersion;
                lastWrite = request.Clone();
            }

            if (outcome == Outcome.LoseAck)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟落库后回执丢失"));
            }

            return new ArchiveAck { Version = record!.Version };
        }
    }
}
