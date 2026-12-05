using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MongoDB.Bson;
using TGame.Business.Properties;
using TGame.Transport;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    internal const string HarvestFacts = "confirmedHarvest";

    private static BsonDocument CaptureHarvest(BsonDocument? head, ArchiveWrite request, BsonDocument update)
    {
        if (head is null || request.EntityType != Player.ArchiveType)
        {
            return update;
        }

        if (request.Full)
        {
            // 全量替换属性，但保留 DBMgr 独有的历史确认事实。
            update.Remove("_id");
            update = new BsonDocument("$set", update);
        }
        const int field = PlayerAttributes.SettlementsFieldNumber;
        if (!request.Fields.TryGetValue(field, out var bytes))
        {
            return update;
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
            dates.Add(prefix + "at", true);
            dates.Add(prefix + "order", new BsonDocument("$type", "timestamp"));
        }
        if (dates.ElementCount > 0)
        {
            dates.Add("lastHarvest", true);
            update.Add("$currentDate", dates);
        }
        return update;
    }
}
