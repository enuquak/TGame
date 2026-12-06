using MongoDB.Bson;
using MongoDB.Driver;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    private const int RewardBatchSize = 50;

    private static async Task SendRewardsAsync(ActivityTables tables, Collections storage, BsonDocument period,
        CancellationToken stop)
    {
        var key = period["_id"];
        var pending = new BsonDocument { { "season", key }, { "sent", false },
            { "reward", new BsonDocument("$ne", BsonNull.Value) } };
        var rows = await tables.Final.Find(pending).Sort(new BsonDocument("rank", 1))
            .Limit(RewardBatchSize).ToListAsync(stop);
        foreach (var row in rows)
        {
            var recipient = row["player"].AsString;
            var reward = row["reward"].AsBsonDocument;
            var mailId = $"activity/{key}/{recipient}";
            var rank = row["rank"].ToInt64();
            await DeliverAsync(storage.Mail, mailId, recipient, "", period["name"].AsString,
                $"本期排名第 {rank} 名，积分 {row["score"].AsDecimal128}。", reward["item"].AsString,
                reward["quantity"].AsInt32, true, stop);
            // 先获得投递确认再标记。中途退出时相同 ID 会读回同一封邮件。
            await tables.Final.UpdateOneAsync(new BsonDocument("_id", row["_id"]),
                Builders<BsonDocument>.Update.Set("sent", true), cancellationToken: stop);
        }
        if (rows.Count < RewardBatchSize)
        {
            await tables.Periods.UpdateOneAsync(new BsonDocument("_id", key),
                Builders<BsonDocument>.Update.Set("awarded", true), cancellationToken: stop);
        }
    }

    // 所有截止前事实已经持久化。先幂等生成逐人行，最后才一次性发布整个快照。
    private static async Task FreezeAsync(ActivityTables tables, BsonDocument period, CancellationToken stop)
    {
        if (period["frozen"].AsBoolean)
        {
            return;
        }
        var season = period["_id"];
        var cutoff = Millis(period, "end");
        // 结榜时从开窗位置完整核对一次，不依赖在线查询推进的临时水位。
        var entireWindow = period.DeepClone().AsBsonDocument;
        entireWindow["until"] = period["start"];
        await ProjectHarvestAsync(tables, entireWindow, cutoff, stop);
        var pipeline = RankPipeline(period, cutoff);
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
