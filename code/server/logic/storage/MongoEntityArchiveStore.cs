using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Server.Engine;
using TGame.Server.Storage;
using TGame.Transport;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore : IEntityArchiveStore, IDisposable
{
    private const int DuplicateKey = 11000;
    private readonly object gate = new();
    private readonly string collection;
    private readonly Func<BsonDocument, CancellationToken, Task<BsonDocument>> execute;
    private MongoClient? client;
    private IMongoDatabase? database;
    private bool disposed;

    public MongoEntityArchiveStore(ServerConfiguration config, EntityStorageOptions options)
    {
        collection = options.CollectionName;
        execute = (command, stop) =>
        {
            if (database == null)
            {
                var settings = config.Mongo ?? throw new InvalidDataException("Missing MongoDB storage configuration.");
                var password = StorageConnections.Password(settings.PasswordVariables.Dbmgr);
                client ??= MongoStorage.CreateClient(settings, password);
                database = client.GetDatabase(settings.DatabaseName);
            }

            return database.RunCommandAsync<BsonDocument>(command, cancellationToken: stop);
        };
    }

    internal MongoEntityArchiveStore(string collection, Func<BsonDocument, CancellationToken, Task<BsonDocument>> execute)
    {
        this.collection = collection;
        this.execute = execute;
    }

    public async Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop)
    {
        ValidateIdentity(request?.EntityId, request?.EntityType);
        var command = new BsonDocument
        {
            { "find", collection },
            { "filter", new BsonDocument("_id", request!.EntityId) },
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
            throw Error(StatusCode.NotFound, "Entity archive does not exist.");
        }

        var record = Decode(batch[0], request.EntityId);
        if (record.EntityType != request.EntityType)
        {
            throw Error(StatusCode.FailedPrecondition, "Entity archive type does not match.");
        }

        return record;
    }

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

        if (!request.Full)
        {
            throw Error(StatusCode.Unimplemented, "Delta archive writes are not implemented.");
        }

        if (request.Removed.Count != 0)
        {
            throw Error(StatusCode.InvalidArgument, "A full archive cannot contain field removals.");
        }

        var replacement = Encode(request);
        var query = new BsonDocument
        {
            { "_id", request.EntityId },
            { "entityType", request.EntityType },
            { "version", request.ExpectedVersion }
        };
        var command = new BsonDocument
        {
            { "findAndModify", collection },
            { "query", query },
            { "update", replacement },
            { "upsert", request.ExpectedVersion == 0 },
            { "new", true }
        };

        try
        {
            var reply = await ExecuteAsync(command, stop);
            if (!reply.TryGetValue("value", out var value))
            {
                throw InvalidRecord();
            }

            if (!value.IsBsonNull)
            {
                var record = Decode(value, request.EntityId);
                if (record.EntityType != request.EntityType ||
                    record.Version != request.ExpectedVersion + 1 ||
                    record.SchemaVersion != request.SchemaVersion ||
                    !record.Fields.Equals(request.Fields))
                {
                    throw Error(StatusCode.DataLoss, "MongoDB returned a different archive after replacement.");
                }

                return new ArchiveAck { Version = record.Version };
            }
        }
        catch (MongoCommandException ex) when (ex.Code == DuplicateKey && request.ExpectedVersion == 0)
        {
            // 并发首写时 upsert 可能触发 _id 唯一键冲突，和未匹配一样按当前记录区分原因。
        }

        await ReadAsync(new ArchiveRead { EntityId = request.EntityId, EntityType = request.EntityType }, stop);
        throw Error(StatusCode.Aborted, "Entity archive version has changed.");
    }

    private async Task<BsonDocument> ExecuteAsync(BsonDocument command, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        try
        {
            Task<BsonDocument> pending;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                pending = execute(command, stop);
            }

            var reply = await pending;
            if (reply == null)
            {
                throw InvalidRecord();
            }

            if (reply.Contains("writeConcernError") || reply.Contains("writeErrors"))
            {
                throw Error(StatusCode.Unavailable, "MongoDB did not confirm the archive operation.");
            }

            if (!reply.TryGetValue("ok", out var ok) || !ok.IsNumeric || ok.ToDouble() != 1)
            {
                throw Error(StatusCode.Unavailable, "MongoDB rejected the archive command.");
            }

            return reply;
        }
        catch (MongoCommandException ex) when (ex.Code == DuplicateKey && command.Contains("upsert") && command["upsert"].AsBoolean)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (RpcException or OperationCanceledException or ObjectDisposedException))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "MongoDB archive operation failed.", ex));
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            client?.Dispose();
        }
    }
}
