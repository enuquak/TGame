using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Logic;

internal static class HomesteadChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var memory = new MemoryArchiveCommands();
        var owner = "101";
        Task<LandView> Use(LandCommand command, string actor = "101") => SendAsync(new ChangeLand
        {
            Owner = owner, Actor = actor, Command = command
        });
        async Task<LandView> SendAsync(ChangeLand request)
        {
            // 每个命令都重开存储，避免由内存状态伪造恢复。
            using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), config.EntityStorage!.CollectionName, memory.ExecuteAsync);
            return await store.LandAsync(request, config, stop);
        }
        var till = new LandCommand { X = 1, Action = LandAction.Till, RequestId = "till" };
        await Reject(StatusCode.PermissionDenied, () => Use(till, "102"));
        await Reject(StatusCode.FailedPrecondition, () => Use(new LandCommand { Action = LandAction.Pave, RequestId = "door" }));
        var land = await Use(till);
        if (land.Tiles.Single().Ground != Ground.Soil || land.Revision != 1 || !land.Equals(await Use(till)))
        {
            throw new Exception("开垦重放修改了同一格或未保存。");
        }
        await Reject(StatusCode.Aborted, () => Use(new LandCommand { X = 1, Action = LandAction.Clear, RequestId = "old" }));
        var clear = new LandCommand { X = 1, Action = LandAction.Clear, RequestId = "clear", Revision = land.Revision };
        if ((await Use(clear)).Tiles.Count != 0)
        {
            throw new Exception("清除地块应恢复静态底图。");
        }
    }

    private static async Task Reject(StatusCode status, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RpcException error) when (error.StatusCode == status)
        {
            return;
        }
        throw new Exception($"应当拒绝为 {status}。");
    }
}
