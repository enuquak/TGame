using Grpc.Core;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class SceneTransitionChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        await logic.InvokeAsync(async () =>
        {
            await CheckReplayAndPositionAsync(logic, services.Ids, deadline.Token);
            await LocalSceneTransferChecks.RunAsync(services, logic, deadline.Token);
            await CheckCompetitionAsync(logic, services.Ids, deadline.Token);
            await CheckFailureAndCloseAsync(logic, services.Ids, deadline.Token);
        }, deadline.Token);
    }

    private static async Task CheckReplayAndPositionAsync(LogicThread logic, IdGenerator ids, CancellationToken stop)
    {
        var visit = new SceneVisit(logic, ids);
        var sceneA = ids.GenId();
        var entryA = ids.GenId();
        var a1 = visit.Start(sceneA, entryA);
        var oldPosition = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = visit.ReportPositionAsync(a1.Version, token =>
        {
            reading.SetResult();
            return oldPosition.Task.WaitAsync(token);
        }, stop);
        await reading.Task.WaitAsync(stop);

        var sceneB = ids.GenId();
        var entryB = ids.GenId();
        var request = ids.GenId();
        var prepares = 0;
        var commits = 0;
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SceneVisitResult> ToBAsync() => visit.TransitionAsync(a1.Version, request, sceneB, async token =>
        {
            prepares++;
            preparing.TrySetResult();
            await release.Task.WaitAsync(token);
            return (sceneB, entryB);
        }, () => commits++, stop);

        var first = ToBAsync();
        await preparing.Task.WaitAsync(stop);
        var duplicate = ToBAsync();
        release.SetResult();
        var b = await first.WaitAsync(stop);
        void CheckReceipt(SceneVisitResult receipt)
        {
            if (receipt.SceneId != sceneB ||
                receipt.EntryId != entryB ||
                receipt.Version != b.Version ||
                prepares != 1 ||
                commits != 1)
            {
                throw new Exception("重复切场应返回 B 的原回执，且只准备、提交一次。");
            }
        }

        CheckReceipt(b);
        CheckReceipt(await duplicate.WaitAsync(stop));
        CheckReceipt(await ToBAsync().WaitAsync(stop));
        if (visit.Version != b.Version || a1.Version == b.Version)
        {
            throw new Exception("A 到 B 的切场未发布新版本。");
        }

        var dungeonPosition = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateDungeon = visit.ReportPositionAsync(b.Version, ct => dungeonPosition.Task.WaitAsync(ct), stop);
        var a2 = await visit.TransitionAsync(b.Version, ids.GenId(), sceneA,
            _ => Task.FromResult((sceneA, entryA)), () => { }, stop);
        if (a2.SceneId != sceneA ||
            a2.EntryId != entryA ||
            a2.Version == a1.Version ||
            a2.Version == b.Version)
        {
            throw new Exception("重新进入同一场景和入口时应获得独立访问版本。");
        }

        var accepted = await visit.ReportPositionAsync(a2.Version, _ => Task.FromResult((31, 47)), stop);
        CheckReceipt(await ToBAsync().WaitAsync(stop));
        oldPosition.SetResult((19, 23));
        dungeonPosition.SetResult((80, 90));
        var staleAccepted = await late.WaitAsync(stop);
        var staleDungeonAccepted = await lateDungeon.WaitAsync(stop);
        if (!accepted ||
            staleAccepted ||
            staleDungeonAccepted ||
            visit.Version != a2.Version ||
            (visit.X, visit.Y) != (31, 47))
        {
            throw new Exception("历史回执重放或 A1、B 迟到的位置更新破坏了 A2 状态。");
        }
    }

    private static async Task CheckCompetitionAsync(LogicThread logic, IdGenerator ids, CancellationToken stop)
    {
        var visit = new SceneVisit(logic, ids);
        var start = visit.Start(ids.GenId(), ids.GenId());
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = 0;
        async Task<bool> CompeteAsync(string scene, string entry)
        {
            SceneVisitResult result;
            try
            {
                result = await visit.TransitionAsync(start.Version, ids.GenId(), scene, async token =>
                {
                    preparing.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return (scene, entry);
                }, () => commits++, stop);
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition)
            {
                return false;
            }

            if (result.SceneId != scene ||
                result.EntryId != entry ||
                result.Version == start.Version ||
                result.Version != visit.Version)
            {
                throw new Exception("竞争成功的请求与已发布的切场状态不符。");
            }

            return true;
        }

        var first = CompeteAsync(ids.GenId(), ids.GenId());
        await preparing.Task.WaitAsync(stop);
        var second = CompeteAsync(ids.GenId(), ids.GenId());
        release.SetResult();
        var winners = await Task.WhenAll(first, second).WaitAsync(stop);
        if (winners[0] == winners[1] || commits != 1)
        {
            throw new Exception("同一旧版本上的不同切场请求应恰有一个成功提交。");
        }
    }

    private static async Task CheckFailureAndCloseAsync(LogicThread logic, IdGenerator ids, CancellationToken stop)
    {
        var visit = new SceneVisit(logic, ids);
        var start = visit.Start(ids.GenId(), ids.GenId());
        if (!await visit.ReportPositionAsync(start.Version, _ => Task.FromResult((13, 17)), stop))
        {
            throw new Exception("初始版本应接受位置更新。");
        }

        var target = ids.GenId();
        var entry = ids.GenId();
        var failure = new InvalidOperationException("模拟提交失败。");
        try
        {
            await visit.TransitionAsync(start.Version, ids.GenId(), target,
                _ => Task.FromResult((target, entry)), () => throw failure, stop);
            throw new Exception("提交失败的切场仍返回成功。");
        }
        catch (InvalidOperationException error) when (error == failure)
        {
        }

        if (visit.Version != start.Version || (visit.X, visit.Y) != (13, 17))
        {
            throw new Exception("提交失败改变了原访问版本或位置。");
        }

        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = visit.ReportPositionAsync(start.Version, async token =>
        {
            reading.SetResult();
            await release.Task.WaitAsync(token);
            return (29, 37);
        }, stop);
        await reading.Task.WaitAsync(stop);

        var pending = visit.TransitionAsync(start.Version, ids.GenId(), target, async token =>
        {
            preparing.SetResult();
            await release.Task.WaitAsync(token);
            return (target, entry);
        }, () => commits++, stop);
        await preparing.Task.WaitAsync(stop);
        visit.Close();
        var closed = (visit.Version, visit.X, visit.Y);
        release.SetResult();
        try
        {
            await pending.WaitAsync(stop);
            throw new Exception("关闭后仍返回了切场成功回执。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition)
        {
        }

        var lateAccepted = await late.WaitAsync(stop);
        if (lateAccepted || commits != 0 || (visit.Version, visit.X, visit.Y) != closed)
        {
            throw new Exception("关门后恢复的切场请求仍执行了提交或改变了状态。");
        }
    }
}
