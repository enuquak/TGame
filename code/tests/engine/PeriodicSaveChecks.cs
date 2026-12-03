using System.Threading.Channels;
using Grpc.Core;
using TGame;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;
using TGame.Transport;

internal static class PeriodicSaveChecks
{
    private sealed class Probe(string id, BaseAttributesState properties, EntityPersistence persistence)
        : PersistentEntity<BaseAttributesState>(id, properties, nameof(Probe), persistence);

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var configured = config.EntitySave ?? throw new Exception("运维 YAML 应加载定时存盘配置。");
        configured.Validate();

        var options = new EntitySaveOptions { IntervalMilliseconds = 600, BatchSize = 3, MaxConcurrency = 2 };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(config);
        logic.Start();

        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var manager = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var store = new Store(options.MaxConcurrency);
        var schema = BusinessPropertySchema.Create();
        var persistence = new EntityPersistence(logic, services.Ids, store);
        Task<Probe> CreateAsync() => manager.CreateAsync(
            id => new Probe(id, new BaseAttributesState(logic, schema), persistence), token);

        var dirty = new HashSet<string>();
        for (int index = 0; index < 2 * options.BatchSize; index++)
        {
            var entity = await CreateAsync();
            await logic.InvokeAsync(() =>
            {
                entity.Properties.Score = 1;
                return Task.CompletedTask;
            }, token);
            dirty.Add(entity.Id);
        }

        var clock = new ManualDelay();
        var peerClock = new ManualDelay();
        EntitySaveScheduler Scheduler(int channel, ManualDelay timer) =>
            new(logic, manager, options, new ServerProcess(ProcessType.BaseSvr, channel), services.Log, timer.WaitAsync);
        var scheduler = Scheduler(1, clock);
        var run = scheduler.RunAsync(token);
        var peer = Scheduler(2, peerClock).RunAsync(token);
        try
        {
            Require(ReferenceEquals(run, scheduler.RunAsync(token)), "重复启动应复用正在运行的调度任务。");
            var phase = await clock.NextAsync(token);
            var peerPhase = await peerClock.NextAsync(token);
            var interval = TimeSpan.FromMilliseconds(options.IntervalMilliseconds);
            Require(phase.Duration >= TimeSpan.Zero && phase.Duration < interval &&
                peerPhase.Duration >= TimeSpan.Zero && peerPhase.Duration < interval &&
                phase.Duration != peerPhase.Duration, "相邻进程的首次存盘应错开在一个周期内。");
            Require(store.Writes.Count == 0, "首次延时结束前不应写入。");

            phase.Advance();
            await store.AtCapacity.Task.WaitAsync(token);
            // 在同一逻辑线程排一道屏障，让本批所有能发起的写入先进入存储。
            await logic.InvokeAsync(() =>
            {
                Require(store.Writes.Count == options.MaxConcurrency, "未确认的写入数超过并发上限。");
                return Task.CompletedTask;
            }, token);
            store.Release.TrySetResult();

            var end = await FinishCycleAsync(0);
            Require(store.Writes.Count == dirty.Count && dirty.SetEquals(store.Writes.Select(write => write.EntityId)),
                "首周期应访问所有脏实体各一次，失败的写入应留待下一周期。");

            var clean = await CreateAsync();
            end.Advance();
            await FinishCycleAsync(dirty.Count);
            Require(store.Writes.Count == dirty.Count + 1 && store.Writes[0].Equals(store.Writes[^1]),
                "下一周期应仅重试确认丢失的原请求。");
            Require(store.Writes.All(write => write.EntityId != clean.Id), "从未修改的实体不应首次落库。");

            async Task<Step> FinishCycleAsync(int previousWrites)
            {
                var elapsed = TimeSpan.Zero;
                while (true)
                {
                    var step = await clock.NextAsync(token);
                    int count = store.Writes.Count;
                    Require(count - previousWrites <= options.BatchSize, "两次延时之间的写入数超过批量上限。");
                    previousWrites = count;
                    elapsed += step.Duration;
                    Require(step.Duration > TimeSpan.Zero && elapsed <= interval, "各批延时应在配置周期内推进。");
                    if (elapsed == interval)
                    {
                        return step;
                    }

                    step.Advance();
                }
            }
        }
        finally
        {
            deadline.Cancel();
            await Task.WhenAll(run, peer).WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    private sealed class Step(TimeSpan duration)
    {
        internal TimeSpan Duration => duration;
        internal TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Advance() => Signal.SetResult();
    }

    private sealed class ManualDelay
    {
        private readonly Channel<Step> steps = Channel.CreateUnbounded<Step>();
        internal ValueTask<Step> NextAsync(CancellationToken stop) => steps.Reader.ReadAsync(stop);

        internal Task WaitAsync(TimeSpan duration, CancellationToken stop)
        {
            var step = new Step(duration);
            steps.Writer.TryWrite(step);
            return step.Signal.Task.WaitAsync(stop);
        }
    }

    private sealed class Store(int capacity) : IEntityArchiveStore
    {
        internal List<ArchiveWrite> Writes { get; } = [];
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AtCapacity { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) =>
            throw new InvalidOperationException("定时存盘不应读取数据库。");

        public async Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            Writes.Add(request.Clone());
            int attempt = Writes.Count;
            if (attempt == capacity)
            {
                AtCapacity.SetResult();
            }

            await Release.Task.WaitAsync(stop);
            if (attempt == 1)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟确认丢失"));
            }

            return new ArchiveAck { Version = request.ExpectedVersion + 1 };
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
