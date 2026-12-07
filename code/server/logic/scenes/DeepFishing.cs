using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

internal static class DeepFishing
{
    private static GridCell? EndCell(DockOptions? dock) => dock?.Deck is { Count: > 0 } deck ? deck[^1] : null;

    internal static bool CanStand(SceneSinglePoint point, PlayerSoul actor) =>
        point.DockStage == DockStage.Open && EndCell(point.DockOptions) == new GridCell(actor.X, actor.Y);

    internal static void RequireDockEnd(SceneSinglePoint point, PlayerSoul actor)
    {
        if (point.DockStage != DockStage.Open)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The fishing dock is closed."));
        }
        RequireEndCell(point.DockOptions, actor.X, actor.Y);
    }

    internal static void RequireEndCell(DockOptions? dock, int x, int y)
    {
        if (EndCell(dock) != new GridCell(x, y))
        {
            throw new RpcException(new Status(StatusCode.OutOfRange, "Stand on the end of the fishing dock."));
        }
    }

    // 深水点只接受入口宿主在本竿抛出时锁定的鱼种。
    internal static string GrantItem(SceneSpawn spawn, string? lockedItem)
    {
        if (spawn.Fishing?.DeepWaterRainItem is not { } rainy)
        {
            if (!string.IsNullOrEmpty(lockedItem))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Unexpected deep-water catch."));
            }
            return spawn.ItemId;
        }
        if (lockedItem == spawn.ItemId || lockedItem == rainy)
        {
            return lockedItem;
        }
        throw new RpcException(new Status(StatusCode.FailedPrecondition, "A cast from the dock end is required."));
    }
}
