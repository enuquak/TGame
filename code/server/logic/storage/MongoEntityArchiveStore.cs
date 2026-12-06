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
    private readonly IServerTimeSource timeSource;
    private readonly Func<BsonDocument, CancellationToken, Task<BsonDocument>> execute;
    private MongoClient? client;
    private IMongoDatabase? database;
    private bool disposed;

    public MongoEntityArchiveStore(ServerConfiguration config, EntityStorageOptions options, IServerTimeSource timeSource)
    {
        ArgumentNullException.ThrowIfNull(timeSource);
        this.timeSource = timeSource;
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

    internal MongoEntityArchiveStore(IServerTimeSource timeSource, string collection,
        Func<BsonDocument, CancellationToken, Task<BsonDocument>> execute)
    {
        ArgumentNullException.ThrowIfNull(timeSource);
        this.collection = collection;
        this.execute = execute;
        this.timeSource = timeSource;
    }

    public async Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop)
    {
        ValidateIdentity(request?.EntityId, request?.EntityType);
        var document = await FindDocumentAsync(collection, request!.EntityId, stop);
        if (document is null)
        {
            throw Error(StatusCode.NotFound, "Entity archive does not exist.");
        }

        var record = Decode(document, request.EntityId);
        if (record.EntityType != request.EntityType)
        {
            throw Error(StatusCode.FailedPrecondition, "Entity archive type does not match.");
        }

        return record;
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
