using Grpc.Core;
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
        var keys = Builders<BsonDocument>.IndexKeys;
        var sparse = new CreateIndexOptions { Sparse = true };
        await tables.Facts.Indexes.CreateManyAsync([
            new CreateIndexModel<BsonDocument>(keys.Ascending("lastHarvest"), sparse),
            new CreateIndexModel<BsonDocument>(keys.Ascending(MongoEntityArchiveStore.LastHarvestGameAt), sparse),
            new CreateIndexModel<BsonDocument>(keys.Ascending(MongoEntityArchiveStore.PendingHarvest), sparse)
        ], stop);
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

    private async Task<long> ReadActivityTimeAsync(CancellationToken stop)
    {
        try
        {
            return await serverTime.ReadServerUnixMsAsync(stop);
        }
        catch (InvalidDataException error)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Invalid server clock offset.", error));
        }
        catch (IOException error)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Activity clock is unavailable.", error));
        }
    }

    private static long Millis(BsonDocument row, string field) => row[field].AsBsonDateTime.MillisecondsSinceEpoch;

    private static async Task ProjectHarvestAsync(ActivityTables tables, BsonDocument period, long cutoff, CancellationToken stop)
    {
        var from = Millis(period, "until");
        if (cutoff <= from || period["frozen"].AsBoolean)
        {
            return;
        }

        var ceiling = new BsonDateTime(cutoff);
        // 预登记在采样之前。封住仍在途的旧样本，之后登记的写入会自然取得截止或更晚的时间。
        await tables.Facts.UpdateManyAsync(Builders<BsonDocument>.Filter.Exists(MongoEntityArchiveStore.PendingHarvest),
            Builders<BsonDocument>.Update.Max(MongoEntityArchiveStore.FloorHarvest, ceiling), cancellationToken: stop);
        await MergeHarvestsAsync(tables, period, new BsonDateTime(from), ceiling, stop);

        await tables.Periods.UpdateOneAsync(new BsonDocument("_id", period["_id"]),
            Builders<BsonDocument>.Update.Max("until", ceiling), cancellationToken: stop);
    }

    private static async Task MergeHarvestsAsync(ActivityTables tables, BsonDocument period, BsonDateTime floor,
        BsonDateTime ceiling, CancellationToken stop)
    {
        var season = period["_id"];
        // 事件行以期号和原始 SettlementId 唯一。重建或中途重试只补缺失行。
        BsonDocument[] pipeline =
        [
            new("$match", new BsonDocument("$or", new BsonArray
            {
                new BsonDocument(MongoEntityArchiveStore.LastHarvestGameAt, new BsonDocument("$gte", floor)),
                new BsonDocument("lastHarvest", new BsonDocument("$gte", floor))
            })),
            new("$project", new BsonDocument("facts", new BsonDocument("$objectToArray", "$" + MongoEntityArchiveStore.HarvestFacts))),
            new("$unwind", "$facts"),
            // 升级前的收据以原有数据库 UTC 计分，升级后每条收据直接持有服务器时间。
            new("$set", new BsonDocument("scoreAt", new BsonDocument("$ifNull",
                new BsonArray { "$facts.v." + MongoEntityArchiveStore.HarvestGameAt, "$facts.v.at" }))),
            new("$match", new BsonDocument
            {
                { "scoreAt", new BsonDocument { { "$gte", floor }, { "$lt", ceiling } } },
                { "facts.v.item", period["item"] }
            }),
            new("$project", new BsonDocument
            {
                { "_id", new BsonDocument { { "season", new BsonDocument("$literal", season) }, { "event", "$facts.v.id" } } },
                { "season", new BsonDocument("$literal", season) }, { "player", "$_id" },
                { "at", "$scoreAt" }, { "order", "$facts.v.order" },
                { "item", "$facts.v.item" }, { "quantity", "$facts.v.quantity" },
                { "points", new BsonDocument("$multiply", new BsonArray {
                    new BsonDocument("$toDecimal", "$facts.v.quantity"), period["rate"] }) }
            }),
            MergeInto(tables.Scores)
        ];
        // 即使当时没有在途写，也取得一次新的 majority 写确认再读取积分来源。
        await tables.Periods.UpdateOneAsync(new BsonDocument("_id", season),
            Builders<BsonDocument>.Update.CurrentDate("scannedAt", UpdateDefinitionCurrentDateType.Timestamp), cancellationToken: stop);
        await RunMergeAsync(tables.Facts, pipeline, stop);
    }

    internal Task MaintainPeriodsAsync(CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var tables = Tables(storage);
        await EnsureActivitiesAsync(tables, stop);
        var periods = await tables.Periods.Find(new BsonDocument("awarded", false)).ToListAsync(stop);
        foreach (var frozen in periods.Where(p => p["frozen"].AsBoolean))
        {
            await SendRewardsAsync(tables, storage, frozen, stop);
        }

        long? now = null;
        foreach (var period in periods)
        {
            if (period["frozen"].AsBoolean)
            {
                continue;
            }
            now ??= await ReadActivityTimeAsync(stop);
            if (now.Value >= Millis(period, "end"))
            {
                await FreezeAsync(tables, period, stop);
                await SendRewardsAsync(tables, storage, period, stop);
            }
            else
            {
                await ProjectHarvestAsync(tables, period, now.Value, stop);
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
