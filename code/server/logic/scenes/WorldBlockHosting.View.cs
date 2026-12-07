using System.Runtime.CompilerServices;
using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class WorldBlockHosting
{
    private sealed class MoveQueue
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal Lease? Destination;
        internal WorldMove? Pending;
    }

    private readonly ConditionalWeakTable<PlayerSoul, MoveQueue> moves = new();

    internal async Task MoveAsync(PlayerSoul soul, MoveScenePlayer request, TimeProvider clock, CancellationToken stop)
    {
        var queue = moves.GetOrCreateValue(soul);
        await queue.Gate.WaitAsync(stop);
        try
        {
            if (soul.Visit.Version != request.Version || soul.Scene != point.Scene)
            {
                throw WorldBlockWorkers.Error(StatusCode.FailedPrecondition, "Visit changed during move.");
            }

            // 先追回上次未确认的移动，然后才消费新序号。
            if (queue.Pending != null)
            {
                if (queue.Pending.Visit == request.Version)
                {
                    await CompleteMoveAsync(soul, queue, clock, stop);
                }
                else
                {
                    queue.Pending = null;
                    queue.Destination = null;
                }
            }

            var space = point.Scene.Space;
            if (!SceneVisit.IsCardinal(request.Dx, request.Dy) || request.Sequence <= 0)
            {
                throw WorldBlockWorkers.Error(StatusCode.InvalidArgument, "Invalid World movement.");
            }
            if (request.Sequence <= soul.Visit.LastSequence)
            {
                return;
            }
            var from = new GridCell(soul.X, soul.Y);
            var to = SceneVisit.NextCell(from, request.Dx, request.Dy, space);
            var destination = leases.GetValueOrDefault(partitions.Locate(from.X, from.Y)) ??
                leases.GetValueOrDefault(partitions.Locate(to.X, to.Y));
            if (destination == null)
            {
                soul.Visit.Move(request.Dx, request.Dy, request.Sequence, space, clock, point);
                return;
            }

            RequireActive(destination);
            queue.Destination = destination;
            queue.Pending = new WorldMove
            {
                Soul = soul.Id, Visit = request.Version, Sequence = request.Sequence, Dx = request.Dx, Dy = request.Dy,
                X = soul.X, Y = soul.Y, Cooling = soul.Visit.Cooling(clock, space), DockOpen = point.DockOpen
            };
            await CompleteMoveAsync(soul, queue, clock, stop);
        }
        finally
        {
            queue.Gate.Release();
        }
    }

    private async Task CompleteMoveAsync(PlayerSoul soul, MoveQueue queue, TimeProvider clock, CancellationToken stop)
    {
        var lease = queue.Destination!;
        var request = queue.Pending!;
        await lease.Serial.WaitAsync(stop);
        try
        {
            WorldMoved? moved;
            if (lease.Frozen != null)
            {
                lease.Frozen.Movements.TryGetValue($"{soul.Id}/{request.Visit}", out moved);
                if (moved?.Request.Sequence != request.Sequence)
                {
                    // 冻结快照证明旧宿主未消费该输入；当前请求重新按现属块路由。
                    queue.Pending = null;
                    queue.Destination = null;
                    return;
                }
            }
            else
            {
                RequireActive(lease);
                var reply = await SendAsync(lease, new WorldBlockCall { Move = request }, stop);
                moved = reply.Moved;
            }

            if (moved?.Request.Equals(request) != true)
            {
                throw WorldBlockWorkers.Error(StatusCode.DataLoss, "World movement receipt mismatch.");
            }
            soul.Visit.ApplyMovement(moved, clock);
            queue.Pending = null;
            queue.Destination = null;
        }
        finally
        {
            lease.Serial.Release();
        }
    }

    internal async Task<SceneView> ReadAsync(PlayerSoul soul, SceneView view, CancellationToken stop)
    {
        // 只替换本次 AOI 已授权的公开实体。自身仍使用带 OWNER 属性的本地回执。
        var members = view.Entities.Where(actor => actor.Id != soul.Id)
            .GroupBy(actor => partitions.Locate(actor.X, actor.Y)).ToArray();
        foreach (var group in members)
        {
            if (!leases.TryGetValue(group.Key, out var lease))
            {
                continue;
            }
            if (lease.Install != null || lease.Returning)
            {
                continue;
            }
            var mirror = await PublishActorsAsync(lease, stop, new WorldObserve { X = soul.X, Y = soul.Y });
            if (mirror.Image == null)
            {
                continue;
            }
            var actors = mirror.Actors.ToDictionary(actor => actor.Id);
            foreach (var actor in group)
            {
                if (actors.TryGetValue(actor.Id, out var observed))
                {
                    view.Entities[view.Entities.IndexOf(actor)] = observed;
                }
                else
                {
                    view.Entities.Remove(actor);
                }
            }
        }

        if (soul.Scene != point.Scene || soul.Visit.Version != view.Version)
        {
            throw WorldBlockWorkers.Error(StatusCode.FailedPrecondition, "Visit changed during observation.");
        }
        // 观察 RPC 让出逻辑线程期间，分块可能已经取回。
        var block = partitions.Locate(soul.X, soul.Y);
        var (host, epoch) = GetBlockOwner(block);
        view.BlockId = block;
        view.BlockHost = host;
        view.BlockEpoch = epoch;
        return view;
    }

    internal (string Host, long Epoch) GetBlockOwner(long block)
    {
        if (leases.GetValueOrDefault(block) is { Install: null } owner)
        {
            return (owner.Host, owner.Key.Epoch);
        }
        return (definition.Host, epochs.GetValueOrDefault(block, 1));
    }
}
