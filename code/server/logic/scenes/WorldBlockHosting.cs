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
        foreach (var block in blocks.Skip(1))
        {
            if (!leases.TryGetValue(block.Id, out var lease))
            {
                if (awaitingTopology.Contains(block.Id))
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
                epochs[block.Id] = epoch;
            }

            try
            {
                if (lease.Returning)
                {
                    await ReturnAsync(lease, stop);
                    continue;
                }

                if (lease.Install != null)
                {
                    var reply = await SendAsync(lease, new WorldBlockCall { Install = lease.Install }, stop);
                    lease.Generation = reply.Generation;
                    lease.Install = null;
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

    private Task<WorldBlockReply> PublishActorsAsync(Lease lease, CancellationToken stop)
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
        return SendAsync(lease, new WorldBlockCall { Mirror = frame }, stop);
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
