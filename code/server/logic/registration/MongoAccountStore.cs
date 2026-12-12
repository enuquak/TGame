using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Server.Engine;
using TGame.Server.Storage;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore(ServerConfiguration config, EntityStorageOptions options,
    IServerTimeSource serverTime) : IAccountStore, IGuildCommands, IDisposable
{
    private sealed record Collections(MongoClient Client, IMongoCollection<BsonDocument> Accounts,
        IMongoCollection<BsonDocument> Characters, GuildStore Guilds)
    {
        internal ChatStore Chat { get; } = new(Characters);
        internal IMongoCollection<BsonDocument> Mail => Characters.Database.GetCollection<BsonDocument>(
            Characters.CollectionNamespace.CollectionName + EntityStorageOptions.MailCollectionSuffix);
    }

    private readonly object gate = new();
    internal Task<string?> FindGuildIdAsync(string baseId, CancellationToken stop) =>
        ConfirmAsync(storage => storage.Guilds.FindGuildIdAsync(baseId, stop));

    public Task<TGame.Business.GuildResult> GuildAsync(TGame.Business.StoredGuildRequest request, CancellationToken stop) =>
        ConfirmAsync(storage => storage.Guilds.ExecuteAsync(request.Actor, request.Command, stop));
    private Collections? collections;
    private int active;
    private bool disposed;

    private Collections Open()
    {
        var settings = config.Mongo ?? throw AccountDirectory.Error(StatusCode.Unavailable, "DBMgr MongoDB configuration is missing.");
        var key = settings.PasswordVariables.Dbmgr;
        var password = string.IsNullOrWhiteSpace(key) ? null : Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(password))
        {
            throw AccountDirectory.Error(StatusCode.Unavailable, "DBMgr MongoDB credential is missing.");
        }

        MongoClient? client = null;
        try
        {
            client = MongoStorage.CreateClient(settings, password);
            var database = client.GetDatabase(settings.DatabaseName).WithWriteConcern(WriteConcern.WMajority)
                .WithReadConcern(ReadConcern.Majority);
            return new Collections(client, database.GetCollection<BsonDocument>(options.AccountCollectionName),
                database.GetCollection<BsonDocument>(options.CharacterCollectionName),
                new GuildStore(database.GetCollection<BsonDocument>(options.GuildCollectionName), config.Farm?.GuildHallBuilders ?? 0));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or MongoException)
        {
            client?.Dispose();
            throw AccountDirectory.Error(StatusCode.Unavailable, "DBMgr MongoDB configuration is invalid.");
        }
        catch
        {
            client?.Dispose();
            throw;
        }
    }

    public Task<StoredAccount?> FindAsync(string name, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var doc = await storage.Accounts.Find(new BsonDocument("_id", name)).FirstOrDefaultAsync(stop);
        return doc is null ? null : Decode(doc);
    });

    public Task<StoredAccount> InsertOrReadAsync(string name, StoredAccount candidate, CancellationToken stop) =>
        ConfirmAsync(async storage =>
        {
            var doc = new BsonDocument
            {
                { "_id", name }, { "accountId", candidate.Id }, { "requestId", candidate.RequestId },
                { "salt", candidate.Salt }, { "hash", candidate.Hash }, { "iterations", candidate.Iterations }
            };
            try
            {
                await storage.Accounts.InsertOneAsync(doc, cancellationToken: stop);
                return candidate;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                var existing = await storage.Accounts.Find(new BsonDocument("_id", name)).FirstOrDefaultAsync(stop);
                return existing is null ? throw Unavailable() : Decode(existing);
            }
        });

    private static StoredAccount Decode(BsonDocument doc) => new()
    {
        Id = doc["accountId"].AsString, RequestId = doc["requestId"].AsString,
        Salt = doc["salt"].AsByteArray, Hash = doc["hash"].AsByteArray, Iterations = doc["iterations"].AsInt32
    };

    private async Task<T> ConfirmAsync<T>(Func<Collections, Task<T>> operation)
    {
        Collections storage;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            storage = collections ??= Open();
            active++;
        }

        try
        {
            return await operation(storage);
        }
        catch (MongoException)
        {
            // 驱动错误可能含命令内容，RPC 只返回可重试的固定说明。
            throw Unavailable();
        }
        catch (TimeoutException)
        {
            throw Unavailable();
        }
        finally
        {
            lock (gate)
            {
                active--;
                if (disposed && active == 0)
                {
                    storage.Client.Dispose();
                }
            }
        }
    }

    private static RpcException Unavailable() => AccountDirectory.Error(StatusCode.Unavailable, "Account storage unavailable.");

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (active == 0)
            {
                collections?.Client.Dispose();
            }
        }
    }
}
