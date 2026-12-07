using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class DockBoardChecks
{
    internal static async Task HandoffAsync(SceneSinglePoint point, LogicThread sceneLogic, IServiceProvider baseServices,
        ServerNode gate, string anchor, PlayerControl control, WorldCoordinatorChecks handoff, CancellationToken stop)
    {
        var host = baseServices.GetRequiredService<ServerNode>();
        var players = baseServices.GetRequiredService<PlayerService>();
        await baseServices.GetRequiredService<LogicThread>().InvokeAsync(async () =>
        {
            var player = await players.OpenAssignedAsync(control.PlayerId, false, stop);
            await player.ApplyMarketAsync(new MarketAsset { Owner = player.Id, Receipt = "stock", Item = "wood", Delta = 2 }, stop);
        }, stop);

        var charged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = await sceneLogic.InvokeAsync(async () =>
        {
            var actor = (PlayerSoul)point.Scene.FindMember(control.SoulId)!;
            actor.BaseHost = host.Name;
            var board = point.DockOptions!.Board;
            await actor.Visit.ReportPositionAsync(actor.Visit.Version, _ => Task.FromResult((board.X, board.Y)), stop);
            var send = point.PayDock ?? throw new Exception("正式场景入口未组装码头扣包。");
            point.PayDock = async (debit, token) =>
            {
                var ack = await send(debit, token);
                if (debit.Command.RequestId == "at-shutdown")
                {
                    throw new RpcException(new Status(StatusCode.DeadlineExceeded, "模拟停服前扣包成功但回执丢失。"));
                }
                charged.TrySetResult();
                await release.Task.WaitAsync(token);
                return ack;
            };
            return new UseSceneDock { Control = control, SceneId = point.Scene.Id, Version = actor.Visit.Version,
                Command = new DockCommand { RequestId = "handoff", ItemId = "wood", Quantity = 1 } };
        }, stop);

        var pending = gate.CallPeerAsync<DockResult>(anchor, request, stop);
        var read = request.Clone();
        read.Command = new DockCommand();
        try
        {
            await charged.Task.WaitAsync(stop);
            await handoff.MoveOutAsync(stop);
            Check((await gate.CallPeerAsync<DockResult>(anchor, read, stop)).Revision == 0,
                "协调点迁出时把在途扣款当成了确认物资。");
        }
        finally
        {
            release.TrySetResult();
        }
        Check((await pending).Revision == 1, "远端协调点生效期间丢失了锚点的扣款回执。");
        await handoff.ReturnAsync(stop);
        var replay = await gate.CallPeerAsync<DockResult>(anchor, request, stop);
        Check(replay.Revision == 1 && replay.Materials.Single(m => m.ItemId == "wood").Delivered == 1,
            "协调点回迁后重复计入或丢失了交物。");
        request.Command.RequestId = "at-shutdown";
        await Reject(StatusCode.DeadlineExceeded, () => gate.CallPeerAsync<DockResult>(anchor, request, stop));
    }

    internal static async Task ReopenAsync(IServiceProvider anchor, ConfiguredSceneChecks.MemoryDirectory directory,
        SceneLocation old, string baseHost, string owner, IWorldCheckpointStore checkpoints, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var scenes = anchor.GetRequiredService<SceneInstances>();
        var logic = anchor.GetRequiredService<LogicThread>();
        directory.BeforePublish = location =>
        {
            var point = (SceneSinglePoint)scenes.Find(location.SceneId)!.Entry!;
            var saved = point.Properties.DockBoard;
            Check(saved?.BoardId == old.SceneId && point.ReadDockMarker() is { Stage: DockStage.Ruined, Revision: 1 },
                "冷重开必须在新入口发布前恢复原板及已交的一件原木。");
            Check(saved!.Contributions[SceneSinglePoint.HarvestKey(owner, "at-shutdown")].Confirmed == false,
                "发布新入口前应已恢复尚待核销的原请求。");
        };
        var create = ActivatorUtilities.CreateFactory<ConfiguredScenes>([typeof(IWorldCheckpointStore)]);
        var runner = create(anchor, [checkpoints]).RunAsync(lifetime.Token);
        try
        {
            var published = directory.Published.Reader.ReadAsync(stop).AsTask();
            if (await Task.WhenAny(runner, published) == runner)
            {
                await runner;
            }
            var (_, current) = await published;
            var boardId = await logic.InvokeAsync(async () =>
            {
                var point = (SceneSinglePoint)scenes.Find(current.SceneId)!.Entry!;
                Check(current.SceneId != old.SceneId && current.EntryId != old.EntryId && scenes.Find(old.SceneId) == null,
                    "重新开场后旧入口仍在使用。");
                while (point.DockRevision == 1)
                {
                    await Task.Delay(10, stop);
                }
                Check(point.ReadDockMarker() is { Stage: DockStage.Frame, Revision: 2 }, "新入口未从 Base 原回执补记在途原木。");
                return point.Properties.DockBoard!.BoardId;
            }, stop);
            var retry = new DockDebit
            {
                BaseId = owner, BaseHost = baseHost, SceneId = current.SceneId, EntryId = current.EntryId, BoardId = boardId,
                Command = new DockCommand { RequestId = "handoff", ItemId = "wood", Quantity = 1 }
            };
            var ack = await anchor.GetRequiredService<DockPayments>().SendAsync(retry, stop);
            bool restored = boardId == old.SceneId;
            Check(restored && ack.Outcome == DockDebitReceipt.Types.Outcome.Paid, "重开后 Base 未按原板身份重放扣款结果。");
            Console.WriteLine($"PASS reopened dock restored={restored} replay={ack.Outcome} revision=2");
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await runner;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // 正常停服排空。
            }
        }
    }
}
