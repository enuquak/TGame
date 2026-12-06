using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using MongoDB.Bson;
using TGame.Business.Properties;
using TGame.Transport;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    internal const string HarvestFacts = "confirmedHarvest";
    internal const string PendingHarvest = "activityPending";
    internal const string FloorHarvest = "activityFloor";
    internal const string LastHarvestGameAt = "lastHarvestGameAt";
    internal const string HarvestGameAt = "gameAt";

    private static BsonDocument MajorityWriteConcern => new("w", "majority");

    private static IReadOnlyList<string> CaptureHarvest(BsonDocument? head, ArchiveWrite request, BsonDocument update)
    {
        if (head is null || request.EntityType != Player.ArchiveType)
        {
            return [];
        }

        // 任意成功的 Player 版本 CAS 都结束此前版本的登记，包括中途退出的写入。
        if (!update.TryGetValue("$unset", out var unset))
        {
            unset = new BsonDocument();
            update.Add("$unset", unset);
        }
        unset.AsBsonDocument.Add(PendingHarvest, 1);

        const int field = PlayerAttributes.SettlementsFieldNumber;
        if (!request.Fields.TryGetValue(field, out var bytes))
        {
            return [];
        }

        var known = new HashSet<string>(StringComparer.Ordinal);
        if (head["fields"].AsBsonDocument.TryGetValue(field.ToString(CultureInfo.InvariantCulture), out var old))
        {
            using var previous = JsonDocument.Parse(old.AsBsonBinaryData.Bytes);
            foreach (var pair in previous.RootElement.EnumerateArray())
            {
                known.Add(pair[0].GetString()!);
            }
        }

        var dates = new BsonDocument();
        var fields = update["$set"].AsBsonDocument;
        var gameAtFields = new List<string>();
        using var current = JsonDocument.Parse(bytes.Memory);
        foreach (var pair in current.RootElement.EnumerateArray())
        {
            var id = pair[0].GetString()!;
            if (!known.Add(id))
            {
                continue;
            }
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
            if (head.GetValue(HarvestFacts, new BsonDocument()).AsBsonDocument.Contains(key))
            {
                continue;
            }
            var prefix = HarvestFacts + "." + key + ".";
            var entry = pair[1];
            fields.Add(prefix + "id", id);
            fields.Add(prefix + "item", entry.GetProperty(SavedSettlement.ItemIdFieldNumber.ToString(CultureInfo.InvariantCulture)).GetString());
            fields.Add(prefix + "quantity", entry.GetProperty(SavedSettlement.QuantityFieldNumber.ToString(CultureInfo.InvariantCulture)).GetInt64());
            gameAtFields.Add(prefix + HarvestGameAt);
            dates.Add(prefix + "at", true);
            dates.Add(prefix + "order", new BsonDocument("$type", "timestamp"));
        }
        if (dates.ElementCount > 0)
        {
            dates.Add("lastHarvest", true);
            update.Add("$currentDate", dates);
        }
        return gameAtFields;
    }

    private async Task<bool> RegisterPendingHarvestAsync(BsonDocument versionQuery, CancellationToken stop)
    {
        var command = new BsonDocument
        {
            { "findAndModify", collection },
            { "query", versionQuery },
            { "update", new BsonDocument("$set", new BsonDocument(PendingHarvest, versionQuery["version"])) },
            { "fields", new BsonDocument("_id", 1) },
            { "new", true },
            { "writeConcern", MajorityWriteConcern }
        };
        var value = await FindAndModifyValueAsync(command, stop);
        if (value.IsBsonNull)
        {
            return false;
        }
        if (value.AsBsonDocument.GetValue("_id", BsonNull.Value) != versionQuery["_id"])
        {
            throw InvalidRecord();
        }

        return true;
    }

    private async Task PrepareHarvestCommitAsync(BsonDocument command, BsonDocument versionQuery,
        IReadOnlyList<string> gameAtFields, CancellationToken stop)
    {
        BsonDateTime gameAt;
        try
        {
            gameAt = new BsonDateTime(await timeSource.ReadServerUnixMsAsync(stop));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The server time source could not confirm the harvest time.", ex));
        }

        var query = versionQuery.DeepClone().AsBsonDocument;
        query.Add(PendingHarvest, versionQuery["version"]);
        query.Add("$or", new BsonArray
        {
            new BsonDocument(FloorHarvest, new BsonDocument("$exists", false)),
            new BsonDocument(FloorHarvest, new BsonDocument("$lte", gameAt))
        });
        command["query"] = query;
        command["writeConcern"] = MajorityWriteConcern;

        var update = command["update"].AsBsonDocument;
        var fields = update["$set"].AsBsonDocument;
        foreach (var path in gameAtFields)
        {
            fields[path] = gameAt;
        }
        update["$max"] = new BsonDocument(LastHarvestGameAt, gameAt);
    }
}
