using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Server.Storage;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore : IAccountStore, IDisposable
{
    private readonly MongoClient client;
    private readonly IMongoDatabase database;
    private readonly IMongoCollection<BsonDocument> accounts;

    public MongoAccountStore(ServerConfiguration config)
    {
        var settings = config.Mongo ?? throw new InvalidDataException("Missing MongoDB storage configuration.");
        client = MongoStorage.CreateClient(settings, StorageConnections.Password(settings.PasswordVariables.Dbmgr));
        database = client.GetDatabase(settings.DatabaseName).WithWriteConcern(WriteConcern.WMajority)
            .WithReadConcern(ReadConcern.Majority);
        accounts = database.GetCollection<BsonDocument>("login_accounts");
    }

    public Task<StoredAccount?> FindAsync(string name, CancellationToken stop) => ConfirmAsync(async () =>
    {
        var doc = await accounts.Find(new BsonDocument("_id", name)).FirstOrDefaultAsync(stop);
        return doc is null ? null : Decode(doc);
    });

    public Task<StoredAccount> InsertOrReadAsync(string name, StoredAccount candidate, CancellationToken stop) =>
        ConfirmAsync(async () =>
        {
            var doc = new BsonDocument
            {
                { "_id", name }, { "accountId", candidate.Id }, { "requestId", candidate.RequestId },
                { "salt", candidate.Salt }, { "hash", candidate.Hash }, { "iterations", candidate.Iterations }
            };
            try
            {
                await accounts.InsertOneAsync(doc, cancellationToken: stop);
                return candidate;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                return await FindAsync(name, stop) ?? throw Unavailable();
            }
        });

    private static StoredAccount Decode(BsonDocument doc) => new()
    {
        Id = doc["accountId"].AsString, RequestId = doc["requestId"].AsString,
        Salt = doc["salt"].AsByteArray, Hash = doc["hash"].AsByteArray, Iterations = doc["iterations"].AsInt32
    };

    private static async Task<T> ConfirmAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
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
    }

    private static RpcException Unavailable() => AccountDirectory.Error(StatusCode.Unavailable, "Account storage unavailable.");

    public void Dispose() => client.Dispose();
}
