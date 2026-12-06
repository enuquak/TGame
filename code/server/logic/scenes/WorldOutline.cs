using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class SceneViewService
{
    internal static WorldBlocksView ReadWorldBlocks(PlayerSoul soul)
    {
        var scene = soul.Scene!;
        if (scene.Partitions is not { } topology || scene.Entry is not SceneSinglePoint point)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "World partitions are unavailable."));
        }

        var space = scene.Space;
        long cellSize = space.WorldPartitions!.CellSize;
        long extent = space.HalfExtent;
        long radius = space.VisibleRadius;
        var view = new WorldBlocksView
        {
            SceneId = scene.Id, Version = soul.Visit.Version, Revision = topology.Revision,
            CurrentBlock = topology.Locate(soul.X, soul.Y)
        };
        // 在同一逻辑线程回合内读取拓扑和所有权，交接期间使用已确认的租约。
        foreach (var block in topology.Blocks)
        {
            var minX = Math.Max(-extent, block.MinX * cellSize);
            var minY = Math.Max(-extent, block.MinY * cellSize);
            var maxX = Math.Min(extent + 1, block.MaxX * cellSize);
            var maxY = Math.Min(extent + 1, block.MaxY * cellSize);
            if (minX > soul.X + radius ||
                minY > soul.Y + radius ||
                maxX <= soul.X - radius ||
                maxY <= soul.Y - radius)
            {
                continue;
            }

            var (host, epoch) = point.Hosting?.GetBlockOwner(block.Id) ?? (string.Empty, 1L);
            view.Blocks.Add(new WorldBlockOutline
            {
                Id = block.Id, MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, Host = host, Epoch = epoch
            });
        }
        return view;
    }
}
