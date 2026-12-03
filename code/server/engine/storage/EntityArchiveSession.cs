using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class EntityArchiveSession
{
    private const int SchemaVersion = 1;
    private readonly LogicThread logic;
    private readonly IdGenerator ids;
    private readonly IEntityArchiveStore store;
    private readonly LinkedList<TaskCompletionSource> saves = [];
    private PendingWrite? pending;
    private int saveCount;
    private bool saveStarted;

    internal EntityArchiveSession(LogicThread logic, IdGenerator ids, IEntityArchiveStore store,
        string id, string entityType, PropertyNode properties)
    {
        this.logic = logic;
        this.ids = ids;
        this.store = store;
        Id = id;
        EntityType = entityType;
        Properties = properties;
    }

    internal string Id { get; }
    internal string EntityType { get; }
    internal PropertyNode Properties { get; }
    public long DatabaseVersion { get; private set; }
    public bool IsSaving => Volatile.Read(ref saveCount) != 0;
    public bool NeedsSave => pending != null || DatabaseVersion == 0 || Properties.HasPersistentChanges;
    internal bool NeedsPeriodicSave => pending != null || Properties.HasPersistentChanges;

    internal async Task LoadAsync(CancellationToken stop)
    {
        logic.VerifyAccess();
        stop.ThrowIfCancellationRequested();
        VerifyCanLoad();
        var record = await store.ReadAsync(new ArchiveRead { EntityId = Id, EntityType = EntityType }, stop);
        stop.ThrowIfCancellationRequested();
        // 等待读取期间逻辑线程可能已执行保存或另一次恢复。
        VerifyCanLoad();
        if (record is null ||
            record.EntityId != Id ||
            record.EntityType != EntityType ||
            record.SchemaVersion != SchemaVersion ||
            record.Version <= 0)
        {
            throw new InvalidDataException($"Invalid archive record for {EntityType} {Id}.");
        }

        Properties.RestoreFull(new PropertySnapshot(record.Fields));
        DatabaseVersion = record.Version;
    }

    private void VerifyCanLoad()
    {
        if (saveStarted || IsSaving || DatabaseVersion != 0)
        {
            throw new InvalidOperationException("Only a fresh archive session can load a record.");
        }
    }

    public Task SaveAsync(CancellationToken stop = default) => ScheduleSaveAsync(false, stop);

    internal Task SaveFinalAsync()
    {
        logic.VerifyAccess();
        Properties.Freeze();
        return ScheduleSaveAsync(true, CancellationToken.None);
    }

    private async Task ScheduleSaveAsync(bool final, CancellationToken stop)
    {
        Interlocked.Increment(ref saveCount);
        try
        {
            if (logic.IsCurrent)
            {
                await SaveOnLogicAsync(final, stop);
                return;
            }

            await logic.InvokeAsync(() => SaveOnLogicAsync(final, stop), stop).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref saveCount);
        }
    }

    private async Task SaveOnLogicAsync(bool final, CancellationToken stop)
    {
        logic.VerifyAccess();
        stop.ThrowIfCancellationRequested();
        if (Properties.IsFrozen && !final)
        {
            throw new InvalidOperationException("The entity is completing its final save.");
        }

        saveStarted = true;
        var entry = saves.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (entry == saves.First)
        {
            entry.Value.SetResult();
        }

        try
        {
            await entry.Value.Task.WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            if (pending is { } previous)
            {
                // 先确认上次结果未知的写入，再采集等待期间留下的修改。
                await WriteAsync(previous, stop);
            }

            if (!NeedsSave)
            {
                return;
            }

            stop.ThrowIfCancellationRequested();
            var snapshot = Properties.CaptureForSave(DatabaseVersion == 0);
            var request = new ArchiveWrite
            {
                EntityId = Id,
                EntityType = EntityType,
                RequestId = ids.GenId(),
                ExpectedVersion = DatabaseVersion,
                SchemaVersion = SchemaVersion,
                Full = snapshot.IsFull
            };
            foreach (var (number, value) in snapshot.Values.Fields)
            {
                request.Fields.Add(number, value);
            }

            request.Removed.Add(snapshot.Removed);
            pending = new PendingWrite(request, snapshot);
            await WriteAsync(pending, stop);
        }
        finally
        {
            bool wasFirst = entry == saves.First;
            saves.Remove(entry);
            if (wasFirst)
            {
                saves.First?.Value.TrySetResult();
            }
        }
    }

    private async Task WriteAsync(PendingWrite write, CancellationToken stop)
    {
        long nextVersion = checked(write.Request.ExpectedVersion + 1);
        ArchiveAck ack;
        try
        {
            ack = await store.WriteAsync(write.Request.Clone(), stop);
        }
        catch (RpcException error) when (error.StatusCode is StatusCode.InvalidArgument
            or StatusCode.FailedPrecondition or StatusCode.Aborted or StatusCode.NotFound
            or StatusCode.PermissionDenied or StatusCode.Unauthenticated or StatusCode.Unimplemented)
        {
            // 明确拒绝的写入可以重新采集；结果未知时保留原请求和快照。
            pending = null;
            throw;
        }

        if (ack?.Version != nextVersion)
        {
            throw new InvalidDataException("The archive acknowledgement did not match the expected next version.");
        }

        Properties.ConfirmSave(write.Snapshot);
        DatabaseVersion = nextVersion;
        pending = null;
    }

    private sealed record PendingWrite(ArchiveWrite Request, PropertySaveSnapshot Snapshot);
}
