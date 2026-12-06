using System.Globalization;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Transport;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    public async Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
    {
        ValidateIdentity(request?.EntityId, request?.EntityType);
        if (!IdText.IsValid(request!.RequestId) ||
            request.SchemaVersion <= 0 ||
            request.ExpectedVersion < 0 ||
            request.ExpectedVersion == long.MaxValue)
        {
            throw Error(StatusCode.InvalidArgument, "Invalid archive request ID, schema or expected version.");
        }

        if (request.Full && request.Removed.Count != 0)
        {
            throw Error(StatusCode.InvalidArgument, "A full archive cannot contain field removals.");
        }

        var removed = new HashSet<int>();
        foreach (int number in request.Removed)
        {
            if (number <= 0 ||
                request.Fields.ContainsKey(number) ||
                !removed.Add(number))
            {
                throw Error(StatusCode.InvalidArgument, "Invalid, conflicting or duplicate archive field removal.");
            }
        }

        var encoded = Encode(request);
        var receipt = MakeReceipt(request);
        var head = await FindDocumentAsync(collection, request.EntityId, stop);
        var replay = await FindReplayAsync(head, receipt, stop);
        if (replay != null)
        {
            return replay;
        }

        ValidateWriteHead(head, request);
        if (!request.Full && request.ExpectedVersion == 0)
        {
            throw Error(StatusCode.FailedPrecondition, "The first archive write must be full.");
        }

        if (head != null)
        {
            await PreserveReceiptAsync(head, stop);
        }

        var query = new BsonDocument
        {
            { "_id", request.EntityId },
            { "entityType", request.EntityType },
            { "version", request.ExpectedVersion }
        };
        var update = MakeUpdate(request, encoded, receipt);
        var gameAtFields = CaptureHarvest(head, request, update);
        var command = new BsonDocument
        {
            { "findAndModify", collection },
            { "query", query },
            { "update", update },
            { "upsert", head == null },
            { "new", true }
        };

        while (true)
        {
            bool pending = gameAtFields.Count > 0 && await RegisterPendingHarvestAsync(query, stop);
            if (gameAtFields.Count == 0 || pending)
            {
                if (gameAtFields.Count > 0)
                {
                    await PrepareHarvestCommitAsync(command, query, gameAtFields, stop);
                }

                try
                {
                    var value = await FindAndModifyValueAsync(command, stop);
                    if (!value.IsBsonNull)
                    {
                        return ConfirmWrite(value, request, receipt);
                    }
                }
                catch (MongoCommandException ex) when (ex.Code == DuplicateKey && head == null)
                {
                    // 并发首写可能触发唯一键冲突，与未匹配一样重读主文档并检查回执。
                }
            }

            head = await FindDocumentAsync(collection, request.EntityId, stop);
            replay = await FindReplayAsync(head, receipt, stop);
            if (replay != null)
            {
                return replay;
            }

            ValidateWriteHead(head, request);
            if (!pending)
            {
                throw Error(StatusCode.Aborted, "Entity archive write condition did not match.");
            }
            if (head!.TryGetValue(FloorHarvest, out var floor) && !floor.IsBsonDateTime)
            {
                throw InvalidRecord();
            }
            // 栅栏先于此次 CAS 提交。背包和事实都未写入，沿用原请求和版本重新登记、采样。
        }
    }

    private async Task<BsonValue> FindAndModifyValueAsync(BsonDocument command, CancellationToken stop)
    {
        var reply = await ExecuteAsync(command, stop);
        if (!reply.TryGetValue("value", out var value) || !(value.IsBsonNull || value.IsBsonDocument))
        {
            throw InvalidRecord();
        }

        return value;
    }

    private static void ValidateWriteHead(BsonDocument? head, ArchiveWrite request)
    {
        if (head == null)
        {
            if (request.ExpectedVersion != 0)
            {
                throw Error(StatusCode.NotFound, "Entity archive does not exist.");
            }

            return;
        }

        var record = Decode(head, request.EntityId);
        if (record.EntityType != request.EntityType)
        {
            throw Error(StatusCode.FailedPrecondition, "Entity archive type does not match.");
        }

        if (record.Version != request.ExpectedVersion)
        {
            throw Error(StatusCode.Aborted, "Entity archive version has changed.");
        }

        if (!request.Full && record.SchemaVersion != request.SchemaVersion)
        {
            throw Error(StatusCode.FailedPrecondition, "Changing the archive schema requires a full write.");
        }
    }

    private static BsonDocument MakeUpdate(ArchiveWrite request, BsonDocument encoded, BsonDocument receipt)
    {
        if (request.Full)
        {
            encoded.Add("lastReceipt", receipt);
            if (request.EntityType == Player.ArchiveType && request.ExpectedVersion > 0)
            {
                // 全量只替换 Player 属性，保留 DBMgr 在同一文档维护的确认事实和封榜栅栏。
                encoded.Remove("_id");
                return new BsonDocument("$set", encoded);
            }

            return encoded;
        }

        var set = new BsonDocument
        {
            { "version", encoded["version"] },
            { "lastReceipt", receipt }
        };
        foreach (var field in encoded["fields"].AsBsonDocument)
        {
            set.Add("fields." + field.Name, field.Value);
        }

        var update = new BsonDocument("$set", set);
        if (request.Removed.Count > 0)
        {
            var unset = new BsonDocument();
            foreach (int number in request.Removed)
            {
                unset.Add("fields." + number.ToString(CultureInfo.InvariantCulture), 1);
            }

            update.Add("$unset", unset);
        }

        return update;
    }

    private static ArchiveAck ConfirmWrite(BsonValue value, ArchiveWrite request, BsonDocument receipt)
    {
        var record = Decode(value, request.EntityId);
        if (record.Version != request.ExpectedVersion + 1 ||
            record.EntityType != request.EntityType ||
            record.SchemaVersion != request.SchemaVersion ||
            !receipt.Equals(value.AsBsonDocument.GetValue("lastReceipt", BsonNull.Value)) ||
            (request.Full && record.Fields.Count != request.Fields.Count))
        {
            throw InvalidRecord();
        }

        foreach (var (number, bytes) in request.Fields)
        {
            if (!record.Fields.TryGetValue(number, out var stored) || !bytes.Equals(stored))
            {
                throw InvalidRecord();
            }
        }

        if (request.Removed.Any(record.Fields.ContainsKey))
        {
            throw InvalidRecord();
        }

        return new ArchiveAck { Version = record.Version };
    }
}
