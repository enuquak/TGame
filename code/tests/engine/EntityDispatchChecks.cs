using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class EntityDispatchChecks
{
    private sealed class Probe(string id, LogicThread logic) : EntityBase(id), IBaseEntityActions
    {
        internal int Adjustments { get; private set; }
        internal int Notices { get; private set; }
        internal TaskCompletionSource<string> RequestKey { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> NoticeText { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseNotice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CounterValue> AdjustAsync(string key, long amount, CancellationToken stop)
        {
            logic.VerifyAccess();
            Adjustments++;
            RequestKey.TrySetResult(key);
            await NoticeText.Task.WaitAsync(stop);
            logic.VerifyAccess();
            return new CounterValue { Value = amount };
        }

        public async Task ReceiveNoticeAsync(string text, CancellationToken stop)
        {
            logic.VerifyAccess();
            Notices++;
            NoticeText.TrySetResult(text);
            await ReleaseNotice.Task.WaitAsync(stop);
            logic.VerifyAccess();
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        logic.Start();

        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var methods = new EntityMethods();
        BaseEntityProtocol.Bind(methods);
        IEntityCalls calls = new EntityDispatcher(logic, entities, methods, services.Log);

        var other = await entities.CreateAsync(id => new Probe(id, logic), token);
        var target = await entities.CreateAsync(id => new Probe(id, logic), token);
        var pending = await logic.InvokeAsync(() =>
            Task.FromResult(entities.BeginCreation(id => new Probe(id, logic))), token);
        try
        {
            await ExpectStatusAsync(StatusCode.Unavailable, () => calls.AdjustAsync(pending.Id, "pending", 1, token), token);
            await calls.ReceiveNoticeAsync(pending.Id, "pending", token).WaitAsync(token);
            await ExpectStatusAsync(StatusCode.Unimplemented,
                () => calls.CallAsync<CounterValue>(target.Id, new EntityNotice(), token), token);
            await ExpectStatusAsync(StatusCode.Unimplemented,
                () => calls.NotifyAsync(target.Id, new CounterAdjustment(), token), token);

            const long amount = -4_294_967_297L;
            var request = calls.AdjustAsync(target.Id, "balance", amount, token);
            if (await target.RequestKey.Task.WaitAsync(token) != "balance" || request.IsCompleted)
            {
                throw new Exception("请求未收到原始键，或在通知到达前已完成。");
            }

            // 通知必须能唤醒同一实体的请求，且发送方必须先于通知处理返回。
            await calls.ReceiveNoticeAsync(target.Id, "继续", token).WaitAsync(token);
            var reply = await request.WaitAsync(token);
            if (reply.Value != amount || await target.NoticeText.Task.WaitAsync(token) != "继续")
            {
                throw new Exception("实体请求或通知未保留原始参数。");
            }

            await logic.InvokeAsync(() =>
            {
                if (target.Adjustments != 1 || target.Notices != 1 ||
                    other.Adjustments != 0 || other.Notices != 0 ||
                    pending.Adjustments != 0 || pending.Notices != 0)
                {
                    throw new Exception("实体派发的目标或执行次数错误。");
                }

                return Task.CompletedTask;
            }, token);
        }
        finally
        {
            target.ReleaseNotice.TrySetResult();
            other.ReleaseNotice.TrySetResult();
            pending.ReleaseNotice.TrySetResult();
            await logic.InvokeAsync(() =>
            {
                entities.Abort(pending);
                return Task.CompletedTask;
            });
        }
    }

    private static async Task ExpectStatusAsync(StatusCode expected, Func<Task> invoke, CancellationToken stop)
    {
        try
        {
            await invoke().WaitAsync(stop);
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
            return;
        }

        throw new Exception($"实体派发应返回 {expected}。");
    }
}
