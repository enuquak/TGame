using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Transport;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    private string ReceiptCollection => collection + TGame.Server.Engine.EntityStorageOptions.ReceiptCollectionSuffix;

    private async Task<BsonDocument?> FindDocumentAsync(string targetCollection, string id, CancellationToken stop)
    {
        var command = new BsonDocument
        {
            { "find", targetCollection },
            { "filter", new BsonDocument("_id", id) },
            // 重投可能先看到另一连接尚在等待多数确认的写入。读取已提交的回执才能回报成功。
            { "readConcern", new BsonDocument("level", "majority") },
            { "limit", 1 },
            { "singleBatch", true }
        };
        var reply = await ExecuteAsync(command, stop);
        if (reply.GetValue("cursor", BsonNull.Value) is not BsonDocument cursor ||
            cursor.GetValue("firstBatch", BsonNull.Value) is not BsonArray batch ||
            batch.Count > 1)
        {
            throw InvalidRecord();
        }

        if (batch.Count == 0)
        {
            return null;
        }

        if (batch[0] is not BsonDocument document || document.GetValue("_id", BsonNull.Value) != id)
        {
            throw InvalidRecord();
        }

        return document;
    }

    private static BsonDocument MakeReceipt(ArchiveWrite request)
    {
        // 长度前缀及排序使同一请求的指纹与 map 插入顺序无关。
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(request.EntityId);
            writer.Write(request.EntityType);
            writer.Write(request.RequestId);
            writer.Write(request.ExpectedVersion);
            writer.Write(request.SchemaVersion);
            writer.Write(request.Full);
            writer.Write(request.Fields.Count);
            foreach (var (number, bytes) in request.Fields.OrderBy(pair => pair.Key))
            {
                writer.Write(number);
                writer.Write(bytes.Length);
                writer.Write(bytes.Span);
            }

            writer.Write(request.Removed.Count);
            foreach (int number in request.Removed.Order())
            {
                writer.Write(number);
            }
        }

        stream.FlushFinalBlock();
        return new BsonDocument
        {
            { "_id", request.EntityId + ":" + request.RequestId },
            { "entityType", request.EntityType },
            { "version", request.ExpectedVersion + 1 },
            { "fingerprint", new BsonBinaryData(hash.Hash!) }
        };
    }

    private async Task<ArchiveAck?> FindReplayAsync(BsonDocument? head, BsonDocument receipt, CancellationToken stop)
    {
        var key = receipt["_id"].AsString;
        var last = head?.GetValue("lastReceipt", BsonNull.Value) as BsonDocument;
        var existing = last?.GetValue("_id", BsonNull.Value) == key
            ? last : await FindDocumentAsync(ReceiptCollection, key, stop);
        if (existing is null)
        {
            return null;
        }

        if (!existing.Equals(receipt))
        {
            throw Error(StatusCode.FailedPrecondition, "The archive request ID was already used for a different write.");
        }

        return new ArchiveAck { Version = receipt["version"].ToInt64() };
    }

    private async Task PreserveReceiptAsync(BsonDocument head, CancellationToken stop)
    {
        if (!head.TryGetValue("lastReceipt", out var value))
        {
            return;
        }

        if (value is not BsonDocument receipt ||
            !receipt.Contains("_id") ||
            !receipt.Contains("fingerprint") ||
            receipt.GetValue("version", BsonNull.Value) != head["version"])
        {
            throw InvalidRecord();
        }

        // 旧回执先确认归档，再允许下一次 CAS 替换主文档。中途退出时两处至少留有一份回执。
        var command = new BsonDocument
        {
            { "findAndModify", ReceiptCollection },
            { "query", new BsonDocument { { "_id", receipt["_id"] }, { "fingerprint", receipt["fingerprint"] } } },
            { "update", receipt },
            { "upsert", true },
            { "new", true }
        };
        try
        {
            var reply = await ExecuteAsync(command, stop);
            if (!reply.GetValue("value", BsonNull.Value).Equals(receipt))
            {
                throw InvalidRecord();
            }
        }
        catch (MongoCommandException error) when (error.Code == DuplicateKey)
        {
            var existing = await FindDocumentAsync(ReceiptCollection, receipt["_id"].AsString, stop);
            if (existing is null || !existing.Equals(receipt))
            {
                throw InvalidRecord();
            }
        }
    }
}
