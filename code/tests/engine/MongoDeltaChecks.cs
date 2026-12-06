using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using TGame.Server.Logic;
using TGame.Transport;

internal static class MongoDeltaChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        const string collection = "delta_checks";
        const string receipts = collection + "_receipts";
        var mongo = new MemoryArchiveCommands();
        var full = new ArchiveWrite
        {
            EntityId = "9007199254740993",
            EntityType = nameof(MongoDeltaChecks),
            SchemaVersion = 1,
            Full = true,
            RequestId = "201",
            Fields =
            {
                [1] = ByteString.CopyFrom(1),
                [2] = ByteString.CopyFrom(2),
                [3] = ByteString.CopyFrom(3)
            }
        };
        var read = new ArchiveRead { EntityId = full.EntityId, EntityType = full.EntityType };
        var delta = full.Clone();
        delta.Full = false;
        delta.RequestId = "202";
        delta.ExpectedVersion = 1;
        delta.Fields.Clear();
        delta.Fields[2] = ByteString.Empty;
        delta.Removed.Add(3);

        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, mongo.ExecuteAsync);
        await CheckAckAsync(store, full, 1, stop);
        mongo.Commands.Clear();

        using var lostReply = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, async (command, token) =>
        {
            var reply = await mongo.ExecuteAsync(command, token);
            if (command.GetValue("findAndModify", "").AsString == collection)
            {
                throw new IOException("主集合已写入，模拟回复丢失。");
            }

            return reply;
        });
        await MongoArchiveChecks.ExpectErrorAsync(() => lostReply.WriteAsync(delta, stop), StatusCode.Unavailable);
        var cas = mongo.Commands.Single(c => c.GetValue("findAndModify", "").AsString == collection);
        var query = cas["query"].AsBsonDocument;
        var update = cas["update"].AsBsonDocument;
        var sets = update["$set"].AsBsonDocument;
        var unsets = update["$unset"].AsBsonDocument;
        if (query["_id"].AsString != delta.EntityId ||
            query["entityType"].AsString != delta.EntityType ||
            query["version"].ToInt64() != delta.ExpectedVersion ||
            sets.Contains("fields") ||
            !sets.Names.Where(n => n.StartsWith("fields.", StringComparison.Ordinal)).SequenceEqual(["fields.2"]) ||
            sets["fields.2"].AsBsonBinaryData.Bytes.Length != 0 ||
            !sets["lastReceipt"].IsBsonDocument ||
            !unsets.Names.SequenceEqual(["fields.3"]))
        {
            throw new Exception("差量 CAS 应在同一次更新中写入回执、清空字段 2 并移除字段 3。");
        }

        // 新适配器只能通过 Mongo 中的回执恢复确认。
        using var retry = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, mongo.ExecuteAsync);
        await CheckAckAsync(retry, delta.Clone(), 2, stop);
        var expected = full.Fields.Clone();
        expected[2] = ByteString.Empty;
        expected.Remove(3);
        async Task CheckStateAsync(long version)
        {
            var record = await retry.ReadAsync(read, stop);
            if (record.Version != version || !record.Fields.Equals(expected))
            {
                throw new Exception($"版本 {version} 的字段、清空值或删除状态与预期不符。");
            }
        }

        await CheckStateAsync(2);
        var conflict = delta.Clone();
        conflict.Fields[2] = ByteString.CopyFrom(0);
        await MongoArchiveChecks.ExpectErrorAsync(() => retry.WriteAsync(conflict, stop), StatusCode.FailedPrecondition);
        var stale = conflict.Clone();
        stale.RequestId = "203";
        await MongoArchiveChecks.ExpectErrorAsync(() => retry.WriteAsync(stale, stop), StatusCode.Aborted);
        await CheckStateAsync(2);

        var next = stale.Clone();
        next.RequestId = "204";
        next.ExpectedVersion = 2;
        next.Removed.Clear();

        // 历史回执写入失败时，主集合必须仍持有上一笔回执。
        var historyId = $"{delta.EntityId}:{delta.RequestId}";
        bool historyAttempted = false;
        using var failedHistory = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, (command, token) =>
        {
            if (command.GetValue("findAndModify", "").AsString == receipts &&
                command["query"]["_id"].AsString == historyId)
            {
                historyAttempted = command.GetValue("upsert", false).AsBoolean;
                return Task.FromResult(new BsonDocument("ok", 0));
            }

            return mongo.ExecuteAsync(command, token);
        });
        await MongoArchiveChecks.ExpectErrorAsync(() => failedHistory.WriteAsync(next, stop), StatusCode.Unavailable);
        if (!historyAttempted)
        {
            throw new Exception("覆盖主回执前应先保存同一实体、同一请求的历史回执。");
        }

        await CheckStateAsync(2);
        await CheckAckAsync(retry, next, 3, stop);
        expected[2] = next.Fields[2];
        await CheckAckAsync(retry, full.Clone(), 1, stop);
        await CheckAckAsync(retry, delta.Clone(), 2, stop);
        await MongoArchiveChecks.ExpectErrorAsync(() => retry.WriteAsync(conflict, stop), StatusCode.FailedPrecondition);
        var changedVersion = delta.Clone();
        changedVersion.ExpectedVersion = 3;
        await MongoArchiveChecks.ExpectErrorAsync(() => retry.WriteAsync(changedVersion, stop), StatusCode.FailedPrecondition);
        var changedRemoval = delta.Clone();
        changedRemoval.Removed.Clear();
        await MongoArchiveChecks.ExpectErrorAsync(() => retry.WriteAsync(changedRemoval, stop), StatusCode.FailedPrecondition);
        var changedSchema = full.Clone();
        changedSchema.SchemaVersion++;
        await MongoArchiveChecks.ExpectErrorAsync(() => retry.WriteAsync(changedSchema, stop), StatusCode.FailedPrecondition);
        await CheckStateAsync(3);
    }

    private static async Task CheckAckAsync(MongoEntityArchiveStore store, ArchiveWrite request, long version, CancellationToken stop)
    {
        var ack = await store.WriteAsync(request, stop);
        if (ack.Version != version)
        {
            throw new Exception($"请求 {request.RequestId} 应确认版本 {version}，实际为 {ack.Version}。");
        }
    }
}
