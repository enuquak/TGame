using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;
using Outcome = TGame.Business.DockDebitReceipt.Types.Outcome;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    private static readonly TimeSpan DockRecoveryInterval = TimeSpan.FromSeconds(2);
    private readonly Dictionary<DockDebit, Task<Outcome>> dockPaymentsInFlight = [];
    internal Func<DockDebit, CancellationToken, Task<DockDebitReceipt>>? PayDock { get; set; }

    internal DockOptions? DockOptions =>
        dock != null && Scene.Kind == SceneKind.World && Properties.DefinitionName == dock.Scene ? dock : null;

    internal long DockRevision => Properties.DockBoard?.Contributions.Values
        .Where(row => row.Confirmed).Sum(row => (long)row.Quantity) ?? 0;

    internal int DeliveredDockItem(string item) => DeliveredDockItem(Properties.DockBoard, item);

    private static int DeliveredDockItem(SavedDockBoardState? board, string item) =>
        board?.Contributions.Values.Where(row => row.Confirmed && row.ItemId == item).Sum(row => row.Quantity) ?? 0;

    internal DockStage DockStage
    {
        get
        {
            if (DockOptions is not { } options || DeliveredDockItem(options.FrameItem) < options.Materials[options.FrameItem])
            {
                return DockStage.Ruined;
            }
            return options.Materials.All(pair => DeliveredDockItem(pair.Key) >= pair.Value) ? DockStage.Open : DockStage.Frame;
        }
    }

    internal DockBoardMarker? ReadDockMarker()
    {
        if (DockOptions is not { } options)
        {
            return null;
        }
        var marker = new DockBoardMarker { X = options.Board.X, Y = options.Board.Y, Stage = DockStage, Revision = DockRevision };
        foreach (var cell in options.Deck)
        {
            marker.Deck.Add(new DockDeckCell { X = cell.X, Y = cell.Y });
        }
        return marker;
    }

    internal async Task ContributeDockAsync(PlayerSoul actor, DockCommand cmd, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var options = DockOptions!;
        DockPayments.ValidateCommand(cmd, options);
        string version = actor.Visit.Version;
        string controller = actor.Controller;
        var debit = await EditDockAsync(board =>
        {
            // 等待前一笔存档期间可能已经离场，预留前复核原控制权与距离。
            if (actor.Scene != Scene || actor.Visit.Version != version || actor.Controller != controller)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "码头访问已过期。");
            }
            if (!actor.InReach(options.Board, Scene.Space.InteractionRadius))
            {
                throw AccountDirectory.Error(StatusCode.OutOfRange, "距离码头收集板太远。");
            }
            return ReserveDock(board, options, actor, cmd);
        }, stop);
        if (debit == null)
        {
            return;
        }

        var outcome = await SettleDockAsync(debit, stop);
        if (outcome == Outcome.Insufficient)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "背包里的交付物料不足。");
        }
        if (outcome == Outcome.Conflict)
        {
            throw AccountDirectory.Error(StatusCode.AlreadyExists, "该请求号已用于另一笔交物。");
        }
    }

    private DockDebit? ReserveDock(SavedDockBoardState board, DockOptions options, PlayerSoul actor, DockCommand cmd)
    {
        string key = HarvestKey(actor.BaseId, cmd.RequestId);
        if (board.Contributions.TryGetValue(key, out var row))
        {
            if (row.ItemId != cmd.ItemId || row.Quantity != cmd.Quantity)
            {
                throw AccountDirectory.Error(StatusCode.AlreadyExists, "该请求号已用于另一笔交物。");
            }
            if (row.Confirmed)
            {
                return null;
            }
        }
        else
        {
            int remaining = options.Materials[cmd.ItemId] - DeliveredDockItem(board, cmd.ItemId);
            if (cmd.Quantity > remaining)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "交物数量超过码头所需余量。");
            }
            int reserved = board.Contributions.Values
                .Where(other => !other.Confirmed && other.ItemId == cmd.ItemId).Sum(other => other.Quantity);
            if (cmd.Quantity > remaining - reserved)
            {
                throw AccountDirectory.Error(StatusCode.Unavailable, "该物料有交付正在确认，请稍后重试。");
            }
            if (PayDock == null || !DockPayments.IsBaseHost(actor.BaseHost))
            {
                throw AccountDirectory.Error(StatusCode.Unavailable, "角色扣包服务暂不可用。");
            }

            row = new DockContributionState(logic, schema)
            {
                BaseId = actor.BaseId, BaseHost = actor.BaseHost, RequestId = cmd.RequestId,
                ItemId = cmd.ItemId, Quantity = cmd.Quantity
            };
            board.Contributions.Add(key, row);
        }

        return DockPayment(board, row);
    }

    private DockDebit DockPayment(SavedDockBoardState board, DockContributionState row) => new()
    {
        BoardId = board.BoardId, BaseId = row.BaseId, BaseHost = row.BaseHost, SceneId = Scene.Id, EntryId = Id,
        Command = new DockCommand { RequestId = row.RequestId, ItemId = row.ItemId, Quantity = row.Quantity }
    };

    private async Task<Outcome> SettleDockAsync(DockDebit debit, CancellationToken stop)
    {
        if (dockPaymentsInFlight.TryGetValue(debit, out var pending))
        {
            return await pending.WaitAsync(stop);
        }

        var work = PayAndConfirmDockAsync(debit, stop);
        dockPaymentsInFlight.Add(debit, work);
        try
        {
            return await work;
        }
        finally
        {
            dockPaymentsInFlight.Remove(debit);
        }
    }

    private async Task<Outcome> PayAndConfirmDockAsync(DockDebit debit, CancellationToken stop)
    {
        var send = PayDock ?? throw AccountDirectory.Error(StatusCode.Unavailable, "码头扣包服务尚未就绪。");
        var receipt = await send(debit, stop);
        if (!debit.Equals(receipt.Debit) || receipt.Outcome is not (Outcome.Paid or Outcome.Insufficient or Outcome.Conflict))
        {
            throw AccountDirectory.Error(StatusCode.DataLoss, "Base 回执与码头预留不符。");
        }
        return await EditDockAsync(board =>
        {
            var key = HarvestKey(debit.BaseId, debit.Command.RequestId);
            if (board.BoardId != debit.BoardId)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "码头快照已移交。");
            }
            if (!board.Contributions.TryGetValue(key, out var row) ||
                row.ItemId != debit.Command.ItemId ||
                row.Quantity != debit.Command.Quantity ||
                (row.Confirmed && receipt.Outcome != Outcome.Paid))
            {
                throw AccountDirectory.Error(StatusCode.DataLoss, "扣包回执与已存交物记录不符。");
            }
            if (receipt.Outcome == Outcome.Paid)
            {
                row.Confirmed = true;
            }
            else
            {
                // 只有 Base 明确拒付才解除预留，超时或断链须按原请求号再查。
                board.Contributions.Remove(key);
            }
            return receipt.Outcome;
        }, stop);
    }

    internal async Task RecoverDockAsync(CancellationToken stop)
    {
        if (Scene.Entry != this)
        {
            return;
        }
        if (dockArchive?.Pending != null)
        {
            try
            {
                await EditDockAsync(_ => true, stop);
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is RpcException or IOException or TimeoutException)
            {
                return;
            }
        }
        if (Properties.DockBoard is not { } board)
        {
            return;
        }
        var pending = board.Contributions.Where(pair => !pair.Value.Confirmed).Select(pair => pair.Key).ToArray();
        foreach (var key in pending)
        {
            stop.ThrowIfCancellationRequested();
            if (Scene.Entry != this || Properties.DockBoard is not { } current)
            {
                return;
            }
            if (!current.Contributions.TryGetValue(key, out var row) || row.Confirmed)
            {
                continue;
            }
            var debit = DockPayment(current, row);
            if (dockPaymentsInFlight.ContainsKey(debit))
            {
                continue;
            }
            try
            {
                await SettleDockAsync(debit, stop);
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is RpcException or IOException or TimeoutException)
            {
                // 失联的角色不阻塞其他物料；该笔保留在快照中，由下轮或重投继续核销。
            }
        }
    }

    private async Task RunDockRecoveryAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(DockRecoveryInterval);
        do
        {
            await RecoverDockAsync(stop);
        }
        while (await timer.WaitForNextTickAsync(stop));
    }
}
