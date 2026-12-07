using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic.Properties;
using Outcome = TGame.Business.DockDebitReceipt.Types.Outcome;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    internal void BindDockPayments(ServerNode node, DockOptions dock)
    {
        node.Methods.Bind<DockDebit, DockDebitReceipt>((peer, debit, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.RouterSvr);
            if (debit.BaseHost != node.Name)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "码头扣包发给了错误的 Base。");
            }
            return PayDockAsync(debit, dock, stop);
        }, queueOnReceive: true);
    }

    private Task<DockDebitReceipt> PayDockAsync(DockDebit debit, DockOptions dock, CancellationToken stop)
    {
        DockPayments.ValidateCommand(debit.Command, dock);
        if (debit.Command.Quantity > dock.Materials[debit.Command.ItemId])
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "交物数量超过码头总需求。");
        }
        return WithAssignedPlayerAsync(debit.BaseId, player => player.PayDockAsync(debit, stop), stop);
    }
}

public sealed partial class Player
{
    internal async Task<DockDebitReceipt> PayDockAsync(DockDebit debit, CancellationToken stop)
    {
        RequireOwner(debit.BaseId);
        stop.ThrowIfCancellationRequested();
        var cmd = debit.Command;
        if (properties.DockDebits.TryGetValue(cmd.RequestId, out var saved))
        {
            if (saved.BoardId != debit.BoardId || saved.ItemId != cmd.ItemId || saved.Quantity != cmd.Quantity)
            {
                return new DockDebitReceipt { Debit = debit, Outcome = Outcome.Conflict };
            }
        }
        else
        {
            long balance = Balance(cmd.ItemId);
            saved = new SavedDockDebitState(logic, schema)
            {
                BoardId = debit.BoardId, ItemId = cmd.ItemId, Quantity = cmd.Quantity, Paid = balance >= cmd.Quantity
            };
            if (saved.Paid)
            {
                properties.Inventory[cmd.ItemId] = balance - cmd.Quantity;
            }
            // 拒付也固定首次结果，补货后迟到的相同请求不能意外扣款。
            properties.DockDebits.Add(cmd.RequestId, saved);
        }

        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }
        return new DockDebitReceipt { Debit = debit, Outcome = saved.Paid ? Outcome.Paid : Outcome.Insufficient };
    }
}
