using MongoDB.Bson;
using MongoDB.Driver;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    private sealed record ActivityTables(IMongoCollection<BsonDocument> Periods,
        IMongoCollection<BsonDocument> Facts, IMongoCollection<BsonDocument> Scores,
        IMongoCollection<BsonDocument> Final);

    private Task? initializeActivities;

    private ActivityTables Tables(Collections storage)
    {
        var db = storage.Characters.Database;
        var prefix = options.CharacterCollectionName + "_activity_";
        return new(db.GetCollection<BsonDocument>(prefix + "periods"), db.GetCollection<BsonDocument>(options.CollectionName),
            db.GetCollection<BsonDocument>(prefix + "scores"), db.GetCollection<BsonDocument>(prefix + "final"));
    }

    private Task EnsureActivitiesAsync(ActivityTables tables, CancellationToken stop)
    {
        lock (gate)
        {
            if (initializeActivities is null || initializeActivities.IsFaulted || initializeActivities.IsCanceled)
            {
                initializeActivities = InitializeActivitiesAsync(tables, stop);
            }
            return initializeActivities.WaitAsync(stop);
        }
    }

    private async Task InitializeActivitiesAsync(ActivityTables tables, CancellationToken stop)
    {
        await tables.Facts.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("lastHarvest"),
            new CreateIndexOptions { Sparse = true }), cancellationToken: stop);
        await tables.Scores.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("season").Ascending("at")),
            cancellationToken: stop);
        await tables.Final.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("season").Ascending("rank")),
            cancellationToken: stop);
        foreach (var p in config.Activities)
        {
            var rewards = new BsonArray(p.Rewards.Select(r => new BsonDocument
            {
                { "through", r.ThroughRank }, { "item", r.ItemId }, { "quantity", r.Quantity }
            }));
            // 期号首次登记后，查询、补账和附件投递均使用同一份数据库快照。
            var values = new BsonDocument
            {
                { "board", p.Board }, { "period", p.Period }, { "name", p.Name },
                { "start", new BsonDateTime(p.Start) }, { "end", new BsonDateTime(p.End) },
                { "item", p.ItemId }, { "rate", p.PointsPerUnit }, { "rewards", rewards },
                { "until", new BsonDateTime(p.Start) }, { "frozen", false }, { "awarded", false }
            };
            await tables.Periods.UpdateOneAsync(new BsonDocument("_id", p.Key), new BsonDocument("$setOnInsert", values),
                new UpdateOptions { IsUpsert = true }, stop);
        }
    }

    private static async Task<long> DatabaseTimeAsync(Collections storage, CancellationToken stop)
    {
        var reply = await storage.Characters.Database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1),
            cancellationToken: stop);
        return reply["localTime"].AsBsonDateTime.MillisecondsSinceEpoch;
    }

    private static long Millis(BsonDocument row, string field) => row[field].AsBsonDateTime.MillisecondsSinceEpoch;

    private static async Task ProjectHarvestAsync(ActivityTables tables, BsonDocument period, long cutoff, CancellationToken stop)
    {
        var from = Millis(period, "until");
        if (cutoff <= from || period["frozen"].AsBoolean)
        {
            return;
        }

        var floor = new BsonDateTime(from);
        var ceiling = new BsonDateTime(cutoff);
        var season = period["_id"];
        // 事件行以期号和原始 SettlementId 唯一。重建或中途重试只补缺失行。
        BsonDocument[] pipeline =
        [
            new("$match", new BsonDocument("lastHarvest", new BsonDocument("$gte", floor))),
            new("$project", new BsonDocument("facts", new BsonDocument("$objectToArray", "$" + MongoEntityArchiveStore.HarvestFacts))),
            new("$unwind", "$facts"),
            new("$match", new BsonDocument
            {
                { "facts.v.at", new BsonDocument { { "$gte", floor }, { "$lt", ceiling } } },
                { "facts.v.item", period["item"] }
            }),
            new("$project", new BsonDocument
            {
                { "_id", new BsonDocument { { "season", new BsonDocument("$literal", season) }, { "event", "$facts.v.id" } } },
                { "season", new BsonDocument("$literal", season) }, { "player", "$_id" },
                { "at", "$facts.v.at" }, { "order", "$facts.v.order" },
                { "item", "$facts.v.item" }, { "quantity", "$facts.v.quantity" },
                { "points", new BsonDocument("$multiply", new BsonArray {
                    new BsonDocument("$toDecimal", "$facts.v.quantity"), period["rate"] }) }
            }),
            MergeInto(tables.Scores)
        ];
        // 先完成一次 majority 写，保证本轮截止前已确认的存档对随后 primary/majority 扫描可见。
        await tables.Periods.UpdateOneAsync(new BsonDocument("_id", season),
            Builders<BsonDocument>.Update.CurrentDate("scannedAt"), cancellationToken: stop);
        await RunMergeAsync(tables.Facts, pipeline, stop);
        await tables.Periods.UpdateOneAsync(new BsonDocument("_id", season),
            Builders<BsonDocument>.Update.Max("until", ceiling), cancellationToken: stop);
    }

    internal Task MaintainPeriodsAsync(CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var tables = Tables(storage);
        await EnsureActivitiesAsync(tables, stop);
        var now = await DatabaseTimeAsync(storage, stop);
        var periods = await tables.Periods.Find(new BsonDocument("awarded", false)).ToListAsync(stop);
        foreach (var period in periods)
        {
            var end = Millis(period, "end");
            if (now >= end)
            {
                await FreezeAsync(tables, period, stop);
                await SendRewardsAsync(tables, storage, period, stop);
            }
            else
            {
                await ProjectHarvestAsync(tables, period, now, stop);
            }
        }
        return true;
    });

    private static BsonDocument MergeInto(IMongoCollection<BsonDocument> collection) =>
        new("$merge", new BsonDocument
        {
            { "into", collection.CollectionNamespace.CollectionName }, { "on", "_id" },
            { "whenMatched", "keepExisting" }, { "whenNotMatched", "insert" }
        });

    private static async Task RunMergeAsync(IMongoCollection<BsonDocument> source, BsonDocument[] pipeline,
        CancellationToken stop)
    {
        using var cursor = await source.AggregateAsync<BsonDocument>(pipeline,
            new AggregateOptions { AllowDiskUse = true }, stop);
        while (await cursor.MoveNextAsync(stop))
        {
            // 读到游标结束，确保 $merge 全部落盘再推进水位。
        }
    }
}
