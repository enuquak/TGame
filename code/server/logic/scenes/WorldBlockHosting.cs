using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    internal WorldBlockHosting? Hosting { get; set; }

    internal WorldBlockImage CaptureBlock(long block)
    {
        var image = new WorldBlockImage();
        foreach (var member in Scene.VisibleMembers())
        {
            var actor = (ISceneVisible)member;
            if (Scene.Partitions!.Locate(actor.X, actor.Y) != block)
            {
                continue;
            }
            image.Actors.Add(SceneViewService.Capture(member, false));
            if (member is SceneResource resource)
            {
                var stock = resource.Stock;
                image.Stocks.Add(resource.Id, new WorldStock
                {
                    Spawn = resource.Spawn.Key, Remaining = stock.Remaining, Round = stock.Round,
                    RefillAt = stock.RefillAtUnixMs
                });
            }
        }

        foreach (var (requestId, saved) in Properties.HarvestRecords)
        {
            if (image.Stocks.ContainsKey(saved.ResourceId))
            {
                image.Grants.Add(requestId, new WorldGrant
                {
                    Target = saved.ResourceId, Round = saved.Round, Item = saved.ItemId,
                    Settlement = saved.SettlementId, Quantity = saved.Quantity
                });
            }
        }
        return image;
    }

    internal void ApplyStock(WorldStock value)
    {
        var stock = Properties.ResourceStocks[value.Spawn];
        stock.Remaining = value.Remaining;
        stock.Round = value.Round;
        stock.RefillAtUnixMs = value.RefillAt;
    }

    internal ResourceHarvest ApplyGrant(WorldGather request, WorldBlockReply result)
    {
        ApplyStock(result.Image.Stocks[request.Target]);
        var key = HarvestKey(request.Role, request.RequestId);
        var grant = result.Grant;
        if (!Properties.HarvestRecords.TryGetValue(key, out var record))
        {
            record = new HarvestRecordState(logic, schema)
            {
                BaseId = request.Role, RequestId = request.RequestId, ResourceId = grant.Target, Round = grant.Round
            };
            if (grant.Settlement.Length != 0)
            {
                record.SettlementId = grant.Settlement;
                record.ItemId = grant.Item;
                record.Quantity = grant.Quantity;
            }
            Properties.HarvestRecords.Add(key, record);
        }
        return Receipt(record);
    }
}

public sealed partial class WorldBlockHosting
{
    private sealed class Lease(WorldBlockKey key, string host, WorldBlockImage install)
    {
        internal WorldBlockKey Key { get; } = key;
        internal string Host { get; } = host;
        internal WorldBlockImage? Install = install;
        internal long Generation;
        internal long MirrorRevision;
        internal bool Returning;
        internal WorldBlockImage? Frozen;
        internal readonly SemaphoreSlim Serial = new(1, 1);
    }

    private readonly SceneSinglePoint point;
    private readonly SceneDefinition definition;
    private readonly WorldBlockTransport transport;
    private readonly WorldPartitions partitions;
    private readonly Dictionary<long, Lease> leases = [];
    private readonly Dictionary<long, long> epochs = [];
    private readonly HashSet<long> awaitingTopology = [];
    private readonly string[] hosts;

    internal WorldBlockHosting(SceneSinglePoint point, SceneDefinition definition, ServerConfiguration config,
        WorldBlockTransport transport)
    {
        this.point = point;
        this.definition = definition;
        this.transport = transport;
        partitions = point.Scene.Partitions!;
        hosts = config.Group.Processes.Where(process => process.Type == ProcessType.SceneSvr && process.Name != definition.Host)
            .Select(process => process.Name).ToArray();
    }

    internal bool Routed(int x, int y) => leases.ContainsKey(partitions.Locate(x, y));

    // NPC 事件和怪物行为使用本机实体实现，执行前必须取回涉及分块的完整写权。
    internal bool RequireLocal(int x, int y)
    {
        if (!leases.TryGetValue(partitions.Locate(x, y), out var lease))
        {
            return true;
        }
        lease.Returning = true;
        return false;
    }

    internal async Task RecallAsync(int x, int y, CancellationToken stop)
    {
        if (!leases.TryGetValue(partitions.Locate(x, y), out var lease))
        {
            return;
        }
        lease.Returning = true;
        if (lease.Install != null)
        {
            throw WorldBlockWorkers.Error(StatusCode.Unavailable, "Waiting for World installation receipt.");
        }
        await ReturnAsync(lease, stop);
    }

    internal async Task RunAsync(CancellationToken stop)
    {
        partitions.CanChange = block =>
        {
            if (!leases.TryGetValue(block.Id, out var lease))
            {
                return true;
            }

            if (lease.Install == null)
            {
                lease.Returning = true;
            }
            return false;
        };
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(point.Scene.Space.WorldPartitions!.SampleMilliseconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                await ReconcileAsync(stop);
            }
        }
        finally
        {
            partitions.CanChange = null;
        }
    }

    internal async Task ReconcileAsync(CancellationToken stop)
    {
        // 保留至少一块在世界入口宿主。接管仅在目标明确受理后发布。
        var blocks = partitions.Blocks;
        awaitingTopology.RemoveWhere(id => blocks.All(block => block.Id != id));
        // 活跃怪物需要在实体宿主运行行为树，优先下放其余块；至少保留一个入口块。
        var busy = point.Scene.VisibleMembers().OfType<SceneMonster>()
            .Select(monster => partitions.Locate(monster.X, monster.Y)).ToHashSet();
        var preferred = blocks.OrderBy(block => busy.Contains(block.Id)).ThenByDescending(block => block.Id).ToArray();
        foreach (var block in preferred)
        {
            if (!leases.TryGetValue(block.Id, out var lease))
            {
                if (busy.Contains(block.Id) || leases.Count >= blocks.Count - 1 || awaitingTopology.Contains(block.Id))
                {
                    continue;
                }

                var epoch = checked(epochs.GetValueOrDefault(block.Id, 1) + 1);
                var key = new WorldBlockKey
                {
                    World = definition.Name, SceneId = point.Scene.Id, EntryId = point.Id, Block = block.Id, Epoch = epoch
                };
                var candidate = await AvailableAsync(key, stop);
                if (candidate == null || !partitions.Blocks.Any(current => current.Id == block.Id))
                {
                    continue;
                }

                lease = new Lease(key, candidate.Name, point.CaptureBlock(block.Id)) { Generation = candidate.Generation };
                leases.Add(block.Id, lease);
            }

            try
            {
                if (lease.Install != null)
                {
                    var reply = await SendAsync(lease, new WorldBlockCall { Install = lease.Install }, stop);
                    lease.Generation = reply.Generation;
                    lease.Install = null;
                }
                if (lease.Returning)
                {
                    await ReturnAsync(lease, stop);
                    continue;
                }
                await PublishActorsAsync(lease, stop);
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.ResourceExhausted && lease.Install != null)
            {
                leases.Remove(block.Id);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                // 可能已受理安装，保持源栅栏，后续沿同一世代重投。
            }
        }
    }

    private async Task<PeerIdentity?> AvailableAsync(WorldBlockKey key, CancellationToken stop)
    {
        foreach (var host in hosts.OrderBy(name => leases.Values.Count(lease => lease.Host == name)))
        {
            try
            {
                var reply = await transport.SendAsync(host, 0, new WorldBlockCall { Key = key, Probe = true }, stop);
                if (reply.RemainingCapacity > 0)
                {
                    return new PeerIdentity(host, reply.Generation);
                }
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                // 探测没有发出任何写入，继续尝试其他宿主。
            }
        }
        return null;
    }

    private async Task ReturnAsync(Lease lease, CancellationToken stop)
    {
        await lease.Serial.WaitAsync(stop);
        try
        {
            if (leases.GetValueOrDefault(lease.Key.Block) != lease)
            {
                return;
            }

            if (lease.Frozen == null)
            {
                var frozen = await SendAsync(lease, new WorldBlockCall { Freeze = true }, stop);
                lease.Frozen = frozen.Image;
            }
            await SendAsync(lease, new WorldBlockCall { Drop = true }, stop);
            foreach (var stock in lease.Frozen.Stocks.Values)
            {
                point.ApplyStock(stock);
            }
            foreach (var (key, grant) in lease.Frozen.Grants)
            {
                var slash = key.IndexOf('/');
                var gather = new WorldGather { Role = key[..slash], RequestId = key[(slash + 1)..], Target = grant.Target };
                point.ApplyGrant(gather, new WorldBlockReply { Grant = grant, Image = lease.Frozen });
            }
            epochs[lease.Key.Block] = checked(lease.Key.Epoch + 1);
            leases.Remove(lease.Key.Block);
            awaitingTopology.Add(lease.Key.Block);
        }
        finally
        {
            lease.Serial.Release();
        }
    }

    private Task<WorldBlockReply> SendAsync(Lease lease, WorldBlockCall call, CancellationToken stop)
    {
        call.Key = lease.Key;
        return transport.SendAsync(lease.Host, lease.Generation, call, stop);
    }

    private void RequireActive(Lease lease)
    {
        if (lease.Install != null || lease.Returning || leases.GetValueOrDefault(lease.Key.Block) != lease)
        {
            throw WorldBlockWorkers.Error(StatusCode.Unavailable, "World block handoff pending.");
        }
    }

    private async Task<WorldBlockReply> PublishActorsAsync(Lease lease, CancellationToken stop, WorldObserve? observer = null)
    {
        var frame = new WorldActors { Revision = ++lease.MirrorRevision };
        foreach (var member in point.Scene.VisibleMembers())
        {
            var visible = (ISceneVisible)member;
            if (partitions.Locate(visible.X, visible.Y) == lease.Key.Block)
            {
                frame.Actors.Add(SceneViewService.Capture(member, false));
            }
        }
        frame.Observer = observer;
        await lease.Serial.WaitAsync(stop);
        try
        {
            if (lease.Returning || leases.GetValueOrDefault(lease.Key.Block) != lease)
            {
                return new WorldBlockReply { Key = lease.Key };
            }
            var reply = await SendAsync(lease, new WorldBlockCall { Mirror = frame }, stop);
            foreach (var stock in reply.Image.Stocks.Values)
            {
                point.ApplyStock(stock);
            }
            return reply;
        }
        finally
        {
            lease.Serial.Release();
        }
    }

    internal async Task<ResourceHarvest> GatherAsync(PlayerSoul actor, SceneResource resource, string requestId, CancellationToken stop)
    {
        var lease = leases[partitions.Locate(resource.X, resource.Y)];
        await lease.Serial.WaitAsync(stop);
        try
        {
            RequireActive(lease);
            if (actor.Scene != point.Scene)
            {
                throw WorldBlockWorkers.Error(StatusCode.FailedPrecondition, "Actor left the world.");
            }

            var request = new WorldGather
            {
                Role = actor.BaseId, RequestId = requestId, Target = resource.Id, ActorX = actor.X, ActorY = actor.Y
            };
            var result = await SendAsync(lease, new WorldBlockCall { Gather = request }, stop);
            return point.ApplyGrant(request, result);
        }
        finally
        {
            lease.Serial.Release();
        }
    }
}
