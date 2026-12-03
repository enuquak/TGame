using Google.Protobuf;
using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class ArchiveQueueChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var first = new ServerProcess(ProcessType.DBMgrSvr, 1);
        var second = new ServerProcess(ProcessType.DBMgrSvr, 2);
        var tenth = new ServerProcess(ProcessType.DBMgrSvr, 10);
        var options = Options(first.Name, second.Name, tenth.Name);
        var reversed = Options(tenth.Name, second.Name, first.Name);
        const string onlineId = "3";
        const string offlineId = "9007199254740993";
        // 固定 FNV-1a 64 位测试向量，成员名称按 Ordinal 排序。
        (string Id, string Target)[] vectors =
        [
            (onlineId, first.Name),
            (offlineId, second.Name),
            ("9223372036854775807", tenth.Name)
        ];
        foreach (var (id, target) in vectors)
        {
            if (options.Select(id) != target || reversed.Select(id) != target)
            {
                throw new Exception($"实体 {id} 在两种成员配置顺序中均应分配给 {target}。");
            }
        }

        await CheckQueueAsync(options, stop);
        var config = TestNodes.LoadConfiguration();
        var db = services.CreateNode(first, config);
        var caller = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        var store = new MemoryStore();
        new EntityArchiveEndpoint(db, options, new EntityStorageQueue(options), store).Bind();
        await using var link = new MemoryPeerConnection(caller, 1, db, 2, services.Ids.GenId(), stop);
        var client = new EntityArchiveClient(caller, reversed);
        var write = new ArchiveWrite
        {
            EntityId = onlineId,
            EntityType = nameof(ArchiveQueueChecks),
            RequestId = services.Ids.GenId(),
            SchemaVersion = 2,
            Full = true,
            Fields = { [7] = ByteString.CopyFromUtf8("存档") }
        };
        var ack = await client.WriteAsync(write, stop);
        var read = new ArchiveRead { EntityId = write.EntityId, EntityType = write.EntityType };
        var record = await client.ReadAsync(read, stop);
        if (ack.Version != 1 ||
            record.Version != ack.Version ||
            record.EntityId != write.EntityId ||
            record.EntityType != write.EntityType ||
            record.SchemaVersion != write.SchemaVersion ||
            !record.Fields.Equals(write.Fields))
        {
            throw new Exception("Base 未能通过 DBMgr 直连写入并读回同一份存档。");
        }

        read.EntityId = offlineId;
        await ExpectStatusAsync(StatusCode.Unavailable, () => client.ReadAsync(read, stop), stop);
        var scene = services.CreateNode(new ServerProcess(ProcessType.SceneSvr, 1), config);
        await using var sceneLink = new MemoryPeerConnection(scene, 3, db, 2, services.Ids.GenId(), stop);
        read.EntityId = write.EntityId;
        await ExpectStatusAsync(StatusCode.PermissionDenied, () => scene.CallPeerAsync<ArchiveRecord>(db.Name, read, stop), stop);
    }

    private static async Task CheckQueueAsync(EntityStorageOptions options, CancellationToken stop)
    {
        const string id = "3";
        const string other = "4";
        var queue = new EntityStorageQueue(options);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(stop);
        int stored = 0;
        var write = queue.RunAsync(id, async token =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return Interlocked.Exchange(ref stored, 1);
        }, stop);

        try
        {
            await entered.Task.WaitAsync(stop);
            var skipped = queue.RunAsync<int>(id, _ => throw new Exception("已取消的排队请求进入了后端。"), cancelled.Token);
            var read = queue.RunAsync(id, _ => Task.FromResult(Volatile.Read(ref stored)), stop);
            await ExpectStatusAsync(StatusCode.ResourceExhausted,
                () => queue.RunAsync(other, _ => Task.FromResult(0), stop), stop);

            cancelled.Cancel();
            try
            {
                await skipped.WaitAsync(stop);
                throw new Exception("排队中的存储请求未取消。");
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
            }

            // 取消释放的槽位可立即服务其他实体，原实体的读仍须等写完成。
            await queue.RunAsync(other, _ => Task.FromResult(0), stop).WaitAsync(stop);
            if (read.IsCompleted)
            {
                throw new Exception("同实体的读在写操作结束前出队。");
            }

            release.SetResult();
            await write.WaitAsync(stop);
            if (await read.WaitAsync(stop) != 1)
            {
                throw new Exception("后续读未看到同一实体前序写入的值。");
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static EntityStorageOptions Options(params string[] members)
    {
        var options = new EntityStorageOptions { Members = members, QueueCapacity = 3 };
        options.Validate();
        return options;
    }

    private static async Task ExpectStatusAsync(StatusCode code, Func<Task> call, CancellationToken stop)
    {
        try
        {
            await call().WaitAsync(stop);
        }
        catch (RpcException error) when (error.StatusCode == code)
        {
            return;
        }

        throw new Exception($"存档请求应返回 {code}。");
    }

    private sealed class MemoryStore : IEntityArchiveStore
    {
        private ArchiveRecord? record;

        public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            record = new ArchiveRecord
            {
                EntityId = request.EntityId,
                EntityType = request.EntityType,
                Version = request.ExpectedVersion + 1,
                SchemaVersion = request.SchemaVersion
            };
            record.Fields.Add(request.Fields);
            return Task.FromResult(new ArchiveAck { Version = record.Version });
        }

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop)
        {
            if (record is null || request.EntityId != record.EntityId || request.EntityType != record.EntityType)
            {
                throw new Exception("内存后端收到未知的存档身份。");
            }

            return Task.FromResult(record);
        }
    }
}
