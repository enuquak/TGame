using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    private const int FriendsPageSize = 30;
    private static readonly FilterDefinitionBuilder<BsonDocument> FriendFilter = Builders<BsonDocument>.Filter;
    private Task? friendIndex;

    internal Task<CharacterLocation> FindFriendYardAsync(string visitor, string owner, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var key = FriendRelationship.PairKey(visitor, owner);
        var friends = storage.Characters.Database.GetCollection<BsonDocument>(options.CharacterCollectionName + EntityStorageOptions.FriendCollectionSuffix);
        var accepted = FriendFilter.Eq("_id", key) & FriendFilter.Eq("status", (int)FriendStatus.Accepted);
        if (!await friends.Find(accepted).AnyAsync(stop))
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "只有已确认的好友才能拜访小院。");
        }

        var character = FriendFilter.Eq("playerId", owner) & FriendFilter.Ne("soulId", "");
        var row = await storage.Characters.Find(character).FirstOrDefaultAsync(stop);
        if (row == null)
        {
            throw AccountDirectory.Error(StatusCode.NotFound, "小院主人不存在。");
        }
        return Location(row);
    });

    internal Task<FriendResult> FriendsAsync(StoredFriends request, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var owner = request.Owner;
        var cmd = request.Command;
        if (!IdText.IsValid(owner) || cmd is null || !Enum.IsDefined(cmd.Operation))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid friend command.");
        }

        var box = storage.Characters.Database.GetCollection<BsonDocument>(options.CharacterCollectionName + EntityStorageOptions.FriendCollectionSuffix);
        if (cmd.Operation == FriendOperation.List)
        {
            return await ListFriendsAsync(storage, box, owner, cmd.Cursor, stop);
        }
        var key = FriendRelationship.PairKey(owner, cmd.OtherId);
        if (!ValidToken(cmd.ApplicationId) || !ValidToken(cmd.ApplyToken))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid friend application ID.");
        }
        if (cmd.Operation is FriendOperation.Apply or FriendOperation.Inspect)
        {
            var character = FriendFilter.Eq("playerId", cmd.OtherId) & FriendFilter.Ne("soulId", "");
            if (!await storage.Characters.Find(character).AnyAsync(stop))
            {
                throw AccountDirectory.Error(StatusCode.NotFound, "Character does not exist.");
            }
        }

        var pair = FriendFilter.Eq("_id", key);
        async Task<FriendRelationship?> Read()
        {
            var doc = await box.Find(pair).FirstOrDefaultAsync(stop);
            return doc == null ? null : DecodeFriend(doc);
        }

        async Task<bool> Save(FriendRelationship? old, FriendRelationship next)
        {
            var doc = new BsonDocument
            {
                { "_id", key }, { "members", new BsonArray { next.Applicant, next.Recipient } },
                { "applicationId", next.ApplicationId }, { "status", (int)next.Status }, { "applyToken", next.ApplyToken }
            };
            if (old == null)
            {
                try
                {
                    await box.InsertOneAsync(doc, cancellationToken: stop);
                    return true;
                }
                catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                {
                    return false;
                }
            }

            var expected = pair & FriendFilter.Eq("applicationId", old.ApplicationId) & FriendFilter.Eq("status", (int)old.Status);
            var updated = await box.ReplaceOneAsync(expected, doc, cancellationToken: stop);
            return updated.MatchedCount == 1;
        }

        var entry = await FriendRelationship.ExecuteAsync(owner, cmd, Read, Save, stop);
        var result = new FriendResult();
        result.Entries.Add(entry);
        return result;
    });

    private static bool ValidToken(string token) => token.Length == 0 || Guid.TryParseExact(token, "N", out _);

    private static FriendRelationship DecodeFriend(BsonDocument row)
    {
        var members = row["members"].AsBsonArray;
        return new FriendRelationship(members[0].AsString, members[1].AsString, row["applicationId"].AsString, (FriendStatus)row["status"].AsInt32, row["applyToken"].AsString);
    }

    private async Task<FriendResult> ListFriendsAsync(Collections storage, IMongoCollection<BsonDocument> box,
        string owner, string cursor, CancellationToken stop)
    {
        if (cursor.Length > 40)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid friend cursor.");
        }

        Task creating;
        lock (gate)
        {
            if (friendIndex == null || friendIndex.IsFaulted || friendIndex.IsCanceled)
            {
                var keys = Builders<BsonDocument>.IndexKeys.Ascending("members").Ascending("_id");
                friendIndex = box.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys), cancellationToken: stop);
            }
            creating = friendIndex;
        }
        await creating.WaitAsync(stop);

        var filter = FriendFilter.Eq("members", owner) & FriendFilter.In("status", new[] { (int)FriendStatus.Pending, (int)FriendStatus.Accepted });
        if (cursor.Length > 0)
        {
            filter &= FriendFilter.Gt("_id", cursor);
        }
        var rows = await box.Find(filter).Sort(Builders<BsonDocument>.Sort.Ascending("_id")).Limit(FriendsPageSize + 1).ToListAsync(stop);
        var result = new FriendResult();
        result.Entries.AddRange(rows.Take(FriendsPageSize).Select(row => DecodeFriend(row).View(owner)));
        if (result.Entries.Count > 0)
        {
            var names = await storage.Characters.Find(FriendFilter.In("playerId", result.Entries.Select(entry => entry.OtherId)))
                .Project(new BsonDocument { { "playerId", 1 }, { "name", 1 } }).ToListAsync(stop);
            var byId = names.ToDictionary(row => row["playerId"].AsString, DisplayName);
            foreach (var entry in result.Entries)
            {
                entry.OtherName = byId.GetValueOrDefault(entry.OtherId, entry.OtherId);
            }
        }
        if (rows.Count > FriendsPageSize)
        {
            result.NextCursor = rows[FriendsPageSize - 1]["_id"].AsString;
        }
        return result;
    }
}
