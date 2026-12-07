using System.Net;
using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using TGame.Server.Logic;
using TGame.Transport;

internal static class MongoArchiveChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        const string collection = "archive_checks";
        const string id = "9007199254740993";
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, mongo.ExecuteAsync);
        var read = new ArchiveRead { EntityId = id, EntityType = nameof(MongoArchiveChecks) };
        var write = new ArchiveWrite
        {
            EntityId = id,
            Full = true,
            RequestId = "101",
            EntityType = read.EntityType,
            SchemaVersion = 7,
            Fields = { [2] = ByteString.Empty, [19] = ByteString.CopyFrom(0, 255, 128, 0) }
        };

        await ExpectErrorAsync(() => store.ReadAsync(read, stop), StatusCode.NotFound);
        var find = mongo.Commands.Single();
        var filter = find["filter"].AsBsonDocument;
        if (find["find"].AsString != collection ||
            filter.ElementCount != 1 ||
            filter["_id"].AsString != id ||
            find["limit"].ToInt32() != 1 ||
            !find["singleBatch"].AsBoolean)
        {
            throw new Exception("读档应按原字符串 ID 从指定集合单批读取一条记录。");
        }

        async Task SaveAndCheckAsync(long version)
        {
            mongo.Commands.Clear();
            var ack = await store.WriteAsync(write, stop);
            var command = mongo.Commands.Single(c => c.GetValue("findAndModify", "").AsString == collection);
            var query = command["query"].AsBsonDocument;
            var update = command["update"].AsBsonDocument;
            if (command["findAndModify"].AsString != collection ||
                !command["new"].AsBoolean ||
                command["upsert"].AsBoolean != (write.ExpectedVersion == 0) ||
                query["_id"].AsString != id ||
                query["entityType"].AsString != write.EntityType ||
                query["version"].ToInt64() != write.ExpectedVersion ||
                update["_id"].AsString != id ||
                update["entityType"].AsString != write.EntityType ||
                update["schemaVersion"].ToInt32() != write.SchemaVersion ||
                update["version"].ToInt64() != version ||
                !update["lastReceipt"].IsBsonDocument ||
                ack.Version != version)
            {
                throw new Exception($"版本 {version} 的条件替换命令或写入确认不符。");
            }

            var fields = update["fields"].AsBsonDocument;
            if (fields.ElementCount != write.Fields.Count)
            {
                throw new Exception("全量替换文档的字段数不符。");
            }
            foreach (var (number, bytes) in write.Fields)
            {
                var name = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var binary = fields[name].AsBsonBinaryData;
                if (binary.SubType != BsonBinarySubType.Binary || !bytes.Span.SequenceEqual(binary.Bytes))
                {
                    throw new Exception($"存档字段 {number} 未保留原始二进制。");
                }
            }

            await CheckRecordAsync(version);
        }

        async Task CheckRecordAsync(long version)
        {
            var record = await store.ReadAsync(read, stop);
            if (record.Version != version ||
                record.EntityId != id ||
                record.EntityType != write.EntityType ||
                record.SchemaVersion != write.SchemaVersion ||
                !record.Fields.Equals(write.Fields))
            {
                throw new Exception($"读回的版本 {version} 与成功写入的全量存档不符。");
            }
        }

        await SaveAndCheckAsync(1);
        var otherId = read.Clone();
        otherId.EntityId = "9007199254740992";
        await ExpectErrorAsync(() => store.ReadAsync(otherId, stop), StatusCode.NotFound);

        write.RequestId = "102";
        write.ExpectedVersion = 1;
        write.SchemaVersion++;
        write.Fields.Remove(2);
        write.Fields[19] = ByteString.CopyFrom(255, 1);
        await SaveAndCheckAsync(2);

        var wrongType = read.Clone();
        wrongType.EntityType += "Other";
        await ExpectErrorAsync(() => store.ReadAsync(wrongType, stop), StatusCode.FailedPrecondition);

        var rejected = write.Clone();
        rejected.Fields.Clear();
        rejected.RequestId = "103";
        await ExpectErrorAsync(() => store.WriteAsync(rejected, stop), StatusCode.Aborted);
        rejected.ExpectedVersion = 0;
        rejected.RequestId = "104";
        await ExpectErrorAsync(() => store.WriteAsync(rejected, stop), StatusCode.Aborted);
        rejected.ExpectedVersion = 2;
        rejected.RequestId = "105";
        rejected.EntityType = wrongType.EntityType;
        await ExpectErrorAsync(() => store.WriteAsync(rejected, stop), StatusCode.FailedPrecondition);

        // 有效版本也可能在执行写命令时失败，调用方不能收到成功确认。
        bool writeAttempted = false;
        using var failing = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, (command, token) =>
        {
            if (command.GetValue("findAndModify", "").AsString == collection)
            {
                writeAttempted = true;
                return Task.FromResult(new BsonDocument
                {
                    { "ok", 1 },
                    { "value", command["update"].DeepClone() },
                    { "writeConcernError", new BsonDocument { { "code", 64 }, { "errmsg", "write concern timeout" } } }
                });
            }

            return mongo.ExecuteAsync(command, token);
        });
        rejected.EntityType = read.EntityType;
        rejected.RequestId = "106";
        await ExpectErrorAsync(() => failing.WriteAsync(rejected, stop), StatusCode.Unavailable);
        if (!writeAttempted)
        {
            throw new Exception("未执行待检查的 Mongo 写命令。");
        }

        await CheckRecordAsync(2);
    }

    internal static async Task ExpectErrorAsync(Func<Task> call, StatusCode expected)
    {
        try
        {
            await call();
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
            return;
        }

        throw new Exception($"存档操作应失败并返回 {expected}。");
    }
}

// 只在命令边界维护 BSON 文档，供使用真实存档适配器的内存检查复用。
internal sealed class MemoryArchiveCommands
{
    private readonly Dictionary<(string Collection, string Id), BsonDocument> records = new();
    internal List<BsonDocument> Commands { get; } = [];

    internal Task<BsonDocument> ExecuteAsync(BsonDocument command, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        lock (records)
        {
            Commands.Add(command.DeepClone().AsBsonDocument);
            if (command.Contains("find"))
            {
                var batch = new BsonArray();
                var filter = command["filter"].AsBsonDocument;
                var candidates = records.Where(r => r.Key.Collection == command["find"].AsString)
                    .Select(r => r.Value).Where(row => Matches(row, filter)).Take(command.GetValue("limit", int.MaxValue).ToInt32());
                foreach (var record in candidates)
                {
                    batch.Add(record.DeepClone());
                }

                return Task.FromResult(new BsonDocument { { "ok", 1 }, { "cursor", new BsonDocument("firstBatch", batch) } });
            }

            if (command.Contains("findAndModify"))
            {
                return Task.FromResult(FindAndModify(command).Add("ok", 1));
            }

            throw new NotSupportedException($"未知的 Mongo 存档命令 {command.GetElement(0).Name}。");
        }
    }

    private static bool Matches(BsonDocument record, BsonDocument query)
    {
        foreach (var field in query)
        {
            if (field.Name == "$or")
            {
                if (!field.Value.AsBsonArray.Any(option => Matches(record, option.AsBsonDocument)))
                {
                    return false;
                }
                continue;
            }

            bool exists = record.TryGetValue(field.Name, out var value);
            if (field.Value is BsonRegularExpression regex && exists && value.IsString &&
                System.Text.RegularExpressions.Regex.IsMatch(value.AsString, regex.Pattern))
            {
                continue;
            }
            if (field.Value is BsonDocument condition)
            {
                if (condition.TryGetValue("$exists", out var expected) && exists == expected.AsBoolean)
                {
                    continue;
                }
                if (condition.TryGetValue("$lte", out var upper) && exists && value.CompareTo(upper) <= 0)
                {
                    continue;
                }
            }
            if (!exists || !value.Equals(field.Value))
            {
                return false;
            }
        }
        return true;
    }

    private BsonDocument FindAndModify(BsonDocument command)
    {
        var query = command["query"].AsBsonDocument;
        var id = query["_id"].AsString;
        var key = (command["findAndModify"].AsString, id);
        records.TryGetValue(key, out var current);
        bool matches = current != null && Matches(current, query);
        if (!matches)
        {
            if (!command.GetValue("upsert", false).AsBoolean)
            {
                return new BsonDocument("value", BsonNull.Value);
            }

            if (current != null)
            {
                var server = new ServerId(new ClusterId(), new DnsEndPoint("memory", 1));
                var error = new BsonDocument { { "ok", 0 }, { "code", 11000 }, { "errmsg", "duplicate _id" } };
                throw new MongoCommandException(new ConnectionId(server), "duplicate _id", command, error);
            }
        }

        var update = command["update"].AsBsonDocument;
        var next = update.DeepClone().AsBsonDocument;
        if (update.GetElement(0).Name.StartsWith('$'))
        {
            next = (current ?? query).DeepClone().AsBsonDocument;
            foreach (var operation in update)
            {
                if (operation.Name == "$setOnInsert" && current != null)
                {
                    continue;
                }

                foreach (var change in operation.Value.AsBsonDocument)
                {
                    var target = next;
                    var path = change.Name.Split('.');
                    foreach (var part in path[..^1])
                    {
                        if (!target.Contains(part))
                        {
                            target[part] = new BsonDocument();
                        }
                        target = target[part].AsBsonDocument;
                    }
                    var name = path[^1];

                    switch (operation.Name)
                    {
                        case "$set":
                        case "$setOnInsert":
                            target[name] = change.Value.DeepClone();
                            break;
                        case "$currentDate":
                            target[name] = change.Value.IsBsonDocument
                                ? new BsonTimestamp(next.GetValue("version", 0).ToInt64())
                                : new BsonDateTime(DateTime.UtcNow);
                            break;
                        case "$unset":
                            target.Remove(name);
                            break;
                        case "$inc":
                            target[name] = checked(target.GetValue(name, 0).ToInt64() + change.Value.ToInt64());
                            break;
                        case "$max":
                            if (!target.TryGetValue(name, out var currentValue) || currentValue.CompareTo(change.Value) < 0)
                            {
                                target[name] = change.Value.DeepClone();
                            }
                            break;
                        default:
                            throw new NotSupportedException(operation.Name);
                    }
                }
            }
        }

        if (!next.Contains("_id"))
        {
            next.Add("_id", id);
        }
        if (next["_id"].AsString != id)
        {
            throw new InvalidOperationException("Mongo 更新不能修改 _id。");
        }

        records[key] = next;
        BsonValue result = next;
        if (!command.GetValue("new", false).AsBoolean)
        {
            result = (BsonValue?)current ?? BsonNull.Value;
        }

        return new BsonDocument("value", result.DeepClone());
    }
}
