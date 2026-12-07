using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 工作块不登记新的 Scene 或居民实体。目录中的世界与入口 ID 在交接前后均稳定。
public sealed class WorldBlockWorkers(ServerConfiguration config, TimeProvider clock)
{
    private sealed class Slot(WorldBlockKey key, WorldBlockImage image)
    {
        internal WorldBlockKey Key { get; } = key.Clone();
        internal WorldBlockImage Image { get; } = image.Clone();
        internal bool Frozen;
        internal long Revision;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<(string Scene, long Block), Slot> slots = [];
    private readonly Dictionary<(string Scene, long Block), long> retired = [];

    internal static RpcException Error(StatusCode code, string reason) => new(new Status(code, reason));

    internal SceneDefinition Definition(WorldBlockKey? key)
    {
        if (key == null ||
            !config.Scenes.TryGetValue(key.World, out var definition) ||
            definition.Kind != SceneKind.World ||
            !IdText.IsValid(key.SceneId) ||
            !IdText.IsValid(key.EntryId) ||
            key.Block < 1 ||
            key.Epoch < 1)
        {
            throw Error(StatusCode.FailedPrecondition, "Invalid World block identity.");
        }

        return definition;
    }

    // 目录已确认新的入口世代后，旧世界的槽位可以释放。晚到的旧世代消息必须失败。
    private readonly Dictionary<string, (long Generation, string World)> published = [];
    private void CheckPublication(WorldBlockKey key, long generation, bool verified)
    {
        lock (gate)
        {
            if (published.TryGetValue(key.World, out var current))
            {
                if (generation < current.Generation ||
                    (generation == current.Generation && current.World != key.SceneId) ||
                    (!verified && generation != current.Generation))
                {
                    throw Error(StatusCode.FailedPrecondition, "Obsolete World publisher.");
                }
                if (generation == current.Generation)
                {
                    return;
                }
                foreach (var id in slots.Keys.Where(id => id.Scene == current.World).ToArray())
                {
                    slots.Remove(id);
                }
                foreach (var id in retired.Keys.Where(id => id.Scene == current.World).ToArray())
                {
                    retired.Remove(id);
                }
            }
            else if (!verified)
            {
                throw Error(StatusCode.FailedPrecondition, "World publisher has not registered here.");
            }
            published[key.World] = (generation, key.SceneId);
        }
    }

    internal WorldBlockReply Apply(WorldBlockCall call, long? generation, bool verified)
    {
        var definition = Definition(call.Key);
        var key = call.Key;
        var id = (key.SceneId, key.Block);
        lock (gate)
        {
            if (generation.HasValue)
            {
                CheckPublication(key, generation.Value, verified);
            }

            if (call.HasProbe)
            {
                return new WorldBlockReply { Key = key.Clone(), RemainingCapacity = config.SceneSpace.WorldHostCapacity - slots.Count };
            }
            slots.TryGetValue(id, out var slot);
            if (call.Install != null)
            {
                if (slot == null || !slot.Key.Equals(key))
                {
                    if (key.Epoch <= retired.GetValueOrDefault(id) ||
                        (slot != null && (!slot.Frozen || key.Epoch <= slot.Key.Epoch)))
                    {
                        throw Error(StatusCode.FailedPrecondition, "Stale World installation.");
                    }

                    if (slot == null && slots.Count >= config.SceneSpace.WorldHostCapacity)
                    {
                        throw Error(StatusCode.ResourceExhausted, "World host capacity exhausted.");
                    }
                    slot = new Slot(key, call.Install);
                    slots[id] = slot;
                }
                // 重投安装不覆盖该世代已应用的写入。
                return new WorldBlockReply { Key = key.Clone() };
            }

            if (call.HasDrop && retired.GetValueOrDefault(id) >= key.Epoch)
            {
                return new WorldBlockReply { Key = key.Clone() };
            }

            if (slot == null || !slot.Key.Equals(key))
            {
                throw Error(StatusCode.FailedPrecondition, "World block epoch mismatch.");
            }

            var reply = new WorldBlockReply { Key = key.Clone() };
            switch (call.OperationCase)
            {
                case WorldBlockCall.OperationOneofCase.Freeze:
                    slot.Frozen = true;
                    reply.Image = slot.Image.Clone();
                    break;
                case WorldBlockCall.OperationOneofCase.Drop when slot.Frozen:
                    slots.Remove(id);
                    retired[id] = key.Epoch;
                    break;
                case WorldBlockCall.OperationOneofCase.Move when !slot.Frozen:
                    reply.Moved = Move(slot, definition, call.Move);
                    break;
                case WorldBlockCall.OperationOneofCase.Gather when !slot.Frozen:
                    var dock = config.Dock?.Scene == definition.Name ? config.Dock : null;
                    reply.Grant = Gather(slot.Image, definition, config.SceneSpace.InteractionRadius, call.Gather, dock);
                    reply.Image = new WorldBlockImage();
                    reply.Image.Stocks.Add(call.Gather.Target, slot.Image.Stocks[call.Gather.Target].Clone());
                    break;
                case WorldBlockCall.OperationOneofCase.Read:
                    reply.Image = slot.Image.Clone();
                    break;
                case WorldBlockCall.OperationOneofCase.Mirror when !slot.Frozen:
                    if (call.Mirror.Revision > slot.Revision)
                    {
                        slot.Image.Actors.Clear();
                        slot.Image.Actors.Add(call.Mirror.Actors.Select(actor => actor.Clone()));
                        slot.Revision = call.Mirror.Revision;
                    }
                    reply.Image = new WorldBlockImage();
                    foreach (var (target, confirmed) in slot.Image.Stocks)
                    {
                        // 观察只投影补货，采集按锚点保存的判定时间实际提交轮次。
                        var stock = confirmed.Clone();
                        var spawn = definition.Spawns.Single(value => value.Key == stock.Spawn);
                        Refill(stock, spawn, clock.GetUtcNow().ToUnixTimeMilliseconds());
                        reply.Image.Stocks.Add(target, stock);
                        var visible = slot.Image.Actors.FirstOrDefault(actor => actor.Id == target);
                        if (visible != null)
                        {
                            visible.Name = stock.Remaining > 0
                                ? $"{spawn.Name} · {stock.Remaining}/{spawn.Capacity}"
                                : $"{spawn.Name} · 待补充";
                        }
                    }
                    if (call.Mirror.Observer != null)
                    {
                        Observe(reply, slot, call.Mirror.Observer);
                    }
                    break;
                case WorldBlockCall.OperationOneofCase.Observe:
                    Observe(reply, slot, call.Observe);
                    break;
                default:
                    throw Error(StatusCode.FailedPrecondition, "Frozen block or invalid operation.");
            }
            return reply;
        }
    }

    private void Observe(WorldBlockReply reply, Slot slot, WorldObserve observer)
    {
        long radius = config.SceneSpace.VisibleRadius;
        foreach (var actor in slot.Image.Actors)
        {
            long dx = (long)actor.X - observer.X;
            long dy = (long)actor.Y - observer.Y;
            if (Math.Abs(dx) <= radius && Math.Abs(dy) <= radius && dx * dx + dy * dy <= radius * radius)
            {
                reply.Actors.Add(actor.Clone());
            }
        }
    }

    private WorldMoved Move(Slot slot, SceneDefinition definition, WorldMove request)
    {
        var space = config.SceneSpace;
        if (!IdText.IsValid(request.Soul) ||
            !IdText.IsValid(request.Visit) ||
            request.Sequence <= 0 ||
            !SceneVisit.IsCardinal(request.Dx, request.Dy))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid World movement.");
        }

        var key = $"{request.Soul}/{request.Visit}";
        slot.Image.Movements.TryGetValue(key, out var prior);
        if (prior != null && request.Sequence <= prior.Request.Sequence)
        {
            if (prior.Request.Equals(request))
            {
                return prior.Clone();
            }
            throw Error(StatusCode.FailedPrecondition, "Stale World movement.");
        }

        // 上一步的 UTC 毫秒会随分块跨进程移交，移动节流使用真实时间。
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = new WorldMoved { Request = request.Clone(), X = request.X, Y = request.Y };
        if (prior != null)
        {
            result.LastStepMs = prior.LastStepMs;
        }

        if (!request.Cooling && (prior == null || now - prior.LastStepMs >= space.MoveIntervalMilliseconds))
        {
            var from = new GridCell(request.X, request.Y);
            var next = SceneVisit.NextCell(from, request.Dx, request.Dy, space);
            var closedDock = !request.DockOpen && config.Dock?.Scene == definition.Name ? config.Dock : null;
            if (SceneSinglePoint.CanWalkStraight(definition.BlockedCells, from, next, closedDock))
            {
                result.X = next.X;
                result.Y = next.Y;
            }
            result.TookStep = true;
            result.LastStepMs = now;
        }

        slot.Image.Movements[key] = result;
        return result.Clone();
    }

    private static void Refill(WorldStock stock, SceneSpawn spawn, long now)
    {
        if (stock.Remaining == 0 && stock.RefillAt > 0 && now >= stock.RefillAt)
        {
            stock.Remaining = spawn.Capacity;
            stock.Round++;
            stock.RefillAt = 0;
        }
    }

    internal static string ValidateGather(WorldGather request, SceneSpawn spawn, long radius, DockOptions? dock)
    {
        if (request.Settlement.Length == 0 || request.DecisionUnixMs <= 0)
        {
            throw Error(StatusCode.InvalidArgument, "Missing World gather intent.");
        }
        long dx = (long)request.ActorX - spawn.X;
        long dy = (long)request.ActorY - spawn.Y;
        if (Math.Abs(dx) > radius || Math.Abs(dy) > radius || dx * dx + dy * dy > radius * radius)
        {
            throw Error(StatusCode.OutOfRange, "Resource outside interaction radius.");
        }
        if (spawn.Fishing?.DeepWaterRainItem != null)
        {
            DeepFishing.RequireEndCell(dock, request.ActorX, request.ActorY);
        }
        return DeepFishing.GrantItem(spawn, request.DeepWaterItem);
    }

    internal static WorldGrant Gather(WorldBlockImage image, SceneDefinition definition, long radius, WorldGather request, DockOptions? dock)
    {
        var receipt = SceneSinglePoint.HarvestKey(request.Role, request.RequestId);
        if (!image.Stocks.TryGetValue(request.Target, out var stock))
        {
            throw Error(StatusCode.NotFound, "Resource is not in this block.");
        }
        if (image.Grants.TryGetValue(receipt, out var prior))
        {
            if (prior.Target != request.Target)
            {
                throw Error(StatusCode.AlreadyExists, "Harvest request belongs to another target.");
            }
            return prior.Clone();
        }

        var spawn = definition.Spawns.Single(value => value.Key == stock.Spawn && value.IsResource);
        var item = ValidateGather(request, spawn, radius, dock);

        var now = DateTimeOffset.FromUnixTimeMilliseconds(request.DecisionUnixMs);
        Refill(stock, spawn, now.ToUnixTimeMilliseconds());

        var grant = new WorldGrant { Target = request.Target, Round = stock.Round };
        if (stock.Remaining > 0)
        {
            stock.Remaining--;
            if (stock.Remaining == 0)
            {
                stock.RefillAt = SceneSinglePoint.RefillDeadline(spawn, now);
            }
            grant.Settlement = request.Settlement;
            grant.Quantity = spawn.YieldQuantity;
            grant.Item = item;
        }
        image.Grants.Add(receipt, grant);
        return grant.Clone();
    }
}
