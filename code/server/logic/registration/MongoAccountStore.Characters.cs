using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    private IMongoCollection<BsonDocument> Characters => database.GetCollection<BsonDocument>("login_characters");

    public Task<CharacterLocation> ReserveAsync(string accountId, string requestId, CharacterLocation candidate,
        CancellationToken stop) => ConfirmAsync(async () =>
    {
        var key = new BsonDocument("_id", accountId + "/" + requestId);
        var doc = new BsonDocument(key)
        {
            { "playerId", candidate.PlayerId }, { "baseName", candidate.BaseName }, { "soulId", "" }
        };
        try
        {
            await Characters.InsertOneAsync(doc, cancellationToken: stop);
            return candidate;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await Characters.Find(key).FirstOrDefaultAsync(stop);
            return existing is null ? throw Unavailable() : Location(existing);
        }
    });

    public Task<CharacterLocation> ConfirmAsync(string accountId, string requestId, CharacterLocation opened,
        CancellationToken stop) => ConfirmAsync(async () =>
    {
        // 首次确认和相同确认的重放均可匹配，不能覆盖另一组 Player/Soul 身份。
        var filter = new BsonDocument
        {
            { "_id", accountId + "/" + requestId }, { "playerId", opened.PlayerId }, { "baseName", opened.BaseName },
            { "soulId", new BsonDocument("$in", new BsonArray { "", opened.SoulId }) }
        };
        var result = await Characters.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Set("soulId", opened.SoulId),
            cancellationToken: stop);
        if (result.MatchedCount != 1)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Character reservation does not match.");
        }

        return opened;
    });

    public Task<CharacterLocation?> FindOwnedAsync(string accountId, string playerId, CancellationToken stop) =>
        ConfirmAsync(async () =>
        {
            var filter = Owned(accountId).Add("playerId", playerId);
            var doc = await Characters.Find(filter).FirstOrDefaultAsync(stop);
            return doc is null ? null : Location(doc);
        });

    public Task<List<string>> ListOwnedAsync(string accountId, CancellationToken stop) => ConfirmAsync(async () =>
    {
        var documents = await Characters.Find(Owned(accountId)).Project(new BsonDocument("playerId", 1)).ToListAsync(stop);
        return documents.Select(doc => doc["playerId"].AsString).ToList();
    });

    // 账号 ID 为规范十进制串；[ID + '/', ID + '0') 只覆盖该账号请求，可走 _id 索引。
    private static BsonDocument Owned(string accountId) => new()
    {
        { "_id", new BsonDocument { { "$gte", accountId + "/" }, { "$lt", accountId + "0" } } },
        { "soulId", new BsonDocument("$ne", "") }
    };

    private static CharacterLocation Location(BsonDocument doc) => new()
    {
        PlayerId = doc["playerId"].AsString, BaseName = doc["baseName"].AsString, SoulId = doc["soulId"].AsString
    };
}
