using Google.Protobuf;
using Grpc.Core;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    private const string DockSlot = "dock-board";
    private sealed record DockWrite(ByteString Data, SceneAttributesState Staged);
    private sealed class DockArchive(IWorldCheckpointStore store, SceneDefinition world, WorldCheckpoint head)
    {
        internal readonly IWorldCheckpointStore Store = store;
        internal readonly SceneDefinition World = world;
        internal WorldCheckpoint Head = head;
        internal DockWrite? Pending;
    }

    private readonly SemaphoreSlim dockWrites = new(1, 1);
    private DockArchive? dockArchive;

    internal async Task OpenDockAsync(IWorldCheckpointStore store, SceneDefinition world, CancellationToken stop)
    {
        var seed = Properties;
        if (seed.DockBoard == null)
        {
            seed = new SceneAttributesState(logic, schema)
            {
                DockBoard = new SavedDockBoardState(logic, schema) { BoardId = Scene.Id }
            };
        }
        var head = await store.OpenAsync(world, DockSlot, DockData(seed), stop);
        InstallDock(ReadDock(head.Data));
        dockArchive = new DockArchive(store, world, head);
    }

    private static ByteString DockData(SceneAttributesState staged) => staged.CaptureFull().Fields[SceneAttributes.DockBoardFieldNumber];

    private SceneAttributesState ReadDock(ByteString data)
    {
        var staged = new SceneAttributesState(logic, schema);
        staged.RestoreFull(new PropertySnapshot(new Dictionary<int, ByteString> { [SceneAttributes.DockBoardFieldNumber] = data }));
        if (!IdText.IsValid(staged.DockBoard?.BoardId))
        {
            throw new InvalidDataException("码头存档缺少有效收集板身份。");
        }
        return staged;
    }

    private void InstallDock(SceneAttributesState staged)
    {
        var board = staged.DockBoard!;
        staged.ClearDockBoard();
        Properties.DockBoard = board;
    }

    private async Task<T> EditDockAsync<T>(Func<SavedDockBoardState, T> edit, CancellationToken stop)
    {
        var archive = dockArchive ?? throw AccountDirectory.Error(StatusCode.Unavailable, "码头存档尚未就绪。");
        await dockWrites.WaitAsync(stop);
        try
        {
            RequireDockEntry();
            await FlushDockAsync(archive, stop);
            var staged = ReadDock(archive.Head.Data);
            var result = edit(staged.DockBoard!);
            var data = DockData(staged);
            if (!data.Equals(archive.Head.Data))
            {
                // 结果未明期间保留同版本、同内容。下一次操作须先核实这次 CAS。
                archive.Pending = new DockWrite(data, staged);
                await FlushDockAsync(archive, stop);
            }
            return result;
        }
        finally
        {
            dockWrites.Release();
        }
    }

    private async Task FlushDockAsync(DockArchive archive, CancellationToken stop)
    {
        if (archive.Pending is { } write)
        {
            var head = await archive.Store.CommitAsync(archive.World, DockSlot, archive.Head, write.Data, stop);
            RequireDockEntry();
            archive.Head = head;
            archive.Pending = null;
            InstallDock(write.Staged);
        }
    }

    private void RequireDockEntry()
    {
        if (Scene.Entry != this)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "码头场景入口已更换。");
        }
    }
}
