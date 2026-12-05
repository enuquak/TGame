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
        if (candidate.Name.Length == 0)
        {
            var legacy = await Characters.Find(key).FirstOrDefaultAsync(stop);
            if (legacy is null || legacy.GetValue("name", "").AsString.Length > 0)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Character name is required.");
            }

            return Location(legacy);
        }

        var doc = new BsonDocument(key)
        {
            { "playerId", candidate.PlayerId }, { "baseName", candidate.BaseName }, { "soulId", "" }, { "name", candidate.Name }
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
        var result = await Characters.FindOneAndUpdateAsync(filter, Builders<BsonDocument>.Update.Set("soulId", opened.SoulId),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, stop);
        if (result is null)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Character reservation does not match.");
        }

        return Location(result);
    });

    public Task<CharacterLocation?> FindOwnedAsync(string accountId, string playerId, CancellationToken stop) =>
        ConfirmAsync(async () =>
        {
            var filter = Owned(accountId).Add("playerId", playerId);
            var doc = await Characters.Find(filter).FirstOrDefaultAsync(stop);
            return doc is null ? null : Location(doc);
        });

    public Task<List<CharacterSummary>> ListOwnedAsync(string accountId, CancellationToken stop) => ConfirmAsync(async () =>
    {
        var projection = new BsonDocument { { "playerId", 1 }, { "name", 1 } };
        var documents = await Characters.Find(Owned(accountId)).Project(projection).ToListAsync(stop);
        return documents.Select(Summary).ToList();
    });

    // 账号 ID 为规范十进制串；[ID + '/', ID + '0') 只覆盖该账号请求，可走 _id 索引。
    private static BsonDocument Owned(string accountId) => new()
    {
        { "_id", new BsonDocument { { "$gte", accountId + "/" }, { "$lt", accountId + "0" } } },
        { "soulId", new BsonDocument("$ne", "") }
    };

    private static string DisplayName(BsonDocument doc)
    {
        var name = doc.GetValue("name", "").AsString;
        return name.Length > 0 ? name : doc["playerId"].AsString;
    }

    internal static CharacterSummary Summary(BsonDocument doc) => new()
    {
        PlayerId = doc["playerId"].AsString, Name = DisplayName(doc)
    };

    internal static CharacterLocation Location(BsonDocument doc) => new()
    {
        PlayerId = doc["playerId"].AsString, BaseName = doc["baseName"].AsString, SoulId = doc["soulId"].AsString,
        Name = DisplayName(doc)
    };
}
