using MongoDB.Bson;
using MongoDB.Driver;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    // 所有截止前事实已经持久化。先幂等生成逐人行，最后才一次性发布整个快照。
    private static async Task FreezeAsync(ActivityTables tables, BsonDocument period, CancellationToken stop)
    {
        if (period["frozen"].AsBoolean)
        {
            return;
        }
        var season = period["_id"];
        var cutoff = Millis(period, "end");
        await ProjectHarvestAsync(tables, period, cutoff, stop);
        var pipeline = RankPipeline(season, cutoff);
        var bands = new BsonArray();
        foreach (var value in period["rewards"].AsBsonArray)
        {
            var gift = value.AsBsonDocument;
            bands.Add(new BsonDocument
            {
                { "case", new BsonDocument("$lte", new BsonArray { "$rank", gift["through"] }) },
                { "then", new BsonDocument("$literal", gift) }
            });
        }

        pipeline.Add(new("$set", new BsonDocument
        {
            { "_id", new BsonDocument { { "season", new BsonDocument("$literal", season) }, { "player", "$player" } } },
            { "season", new BsonDocument("$literal", season) }, { "sent", false },
            { "reward", new BsonDocument("$switch", new BsonDocument { { "branches", bands }, { "default", BsonNull.Value } }) }
        }));
        pipeline.Add(MergeInto(tables.Final));
        await RunMergeAsync(tables.Scores, pipeline.ToArray(), stop);
        await tables.Periods.UpdateOneAsync(new BsonDocument("_id", season),
            Builders<BsonDocument>.Update.Set("frozen", true), cancellationToken: stop);
    }
}
