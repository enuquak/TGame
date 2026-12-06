using System.Globalization;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    private const int DefaultPageSize = 10;
    private const int MaximumPageSize = 50;

    private static List<BsonDocument> RankPipeline(BsonDocument period, long cutoff) =>
    [
        new("$match", new BsonDocument
        {
            { "season", period["_id"] },
            { "at", new BsonDocument
                {
                    { "$gte", period["start"] }, { "$lt", new BsonDateTime(cutoff) }
                }
            }
        }),
        new("$group", new BsonDocument
        {
            { "_id", "$player" }, { "score", new BsonDocument("$sum", "$points") },
            { "order", new BsonDocument("$max", "$order") }
        }),
        new("$project", new BsonDocument { { "_id", 0 }, { "player", "$_id" }, { "score", 1 }, { "order", 1 } }),
        new("$setWindowFields", new BsonDocument
        {
            { "sortBy", new BsonDocument { { "score", -1 }, { "order", 1 }, { "player", 1 } } },
            { "output", new BsonDocument("rank", new BsonDocument
                { { "$sum", 1 }, { "window", new BsonDocument("documents", new BsonArray { "unbounded", "current" }) } }) }
        })
    ];

    private sealed record Position(long Cutoff, Decimal128 Score, long Order, string Player)
    {
        internal static Position? Read(string raw, string season, long latest)
        {
            if (raw.Length == 0)
            {
                return null;
            }
            var parts = raw.Split('|');
            if (raw.Length > 250 ||
                parts.Length != 5 ||
                parts[0] != season ||
                !long.TryParse(parts[1], out var cutoff) ||
                cutoff < 0 || cutoff > latest ||
                !decimal.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var score) ||
                !long.TryParse(parts[3], out var order) ||
                !IdText.IsValid(parts[4]))
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid rank page cursor.");
            }
            return new(cutoff, new Decimal128(score), order, parts[4]);
        }

        internal BsonDocument After()
        {
            var order = new BsonTimestamp(Order);
            return new("$or", new BsonArray
            {
                new BsonDocument("score", new BsonDocument("$lt", Score)),
                new BsonDocument { { "score", Score }, { "order", new BsonDocument("$gt", order) } },
                new BsonDocument { { "score", Score }, { "order", order }, { "player", new BsonDocument("$gt", Player) } }
            });
        }
    }

    internal Task<ActivityPage> RanksAsync(StoredActivity request, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        if (!IdText.IsValid(request.Owner) || request.Query is null || request.Query.Limit is < 0 or > MaximumPageSize)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid activity query.");
        }
        var tables = Tables(storage);
        await EnsureActivitiesAsync(tables, stop);
        var periods = await tables.Periods.Find(FilterDefinition<BsonDocument>.Empty)
            .Sort(Builders<BsonDocument>.Sort.Descending("start").Ascending("_id")).ToListAsync(stop);
        var result = new ActivityPage { Owner = request.Owner };
        var key = request.Query.Season;
        var selected = periods.Find(p => p["_id"] == key);
        if (key.Length != 0 && selected is null)
        {
            throw AccountDirectory.Error(StatusCode.NotFound, "Unknown activity period.");
        }

        long now = long.MinValue;
        if (periods.Exists(p => !p["frozen"].AsBoolean))
        {
            try
            {
                now = await ReadActivityTimeAsync(stop);
            }
            catch (RpcException e) when (selected is not null && selected["frozen"].AsBoolean &&
                e.StatusCode is StatusCode.Unavailable or StatusCode.FailedPrecondition)
            {
                // 调时服务暂不可用时，仍可查询已发布的最终榜。
                periods.RemoveAll(p => !p["frozen"].AsBoolean);
            }
        }
        foreach (var period in periods)
        {
            result.Seasons.Add(Describe(period, now));
        }
        if (selected is null)
        {
            key = result.Seasons.FirstOrDefault(p => p.Phase == ActivityPhase.Open)?.Key ??
                result.Seasons.FirstOrDefault()?.Key ?? "";
            selected = periods.Find(p => p["_id"] == key);
            if (selected is null)
            {
                return result;
            }
        }

        var end = Millis(selected, "end");
        bool closed = selected["frozen"].AsBoolean || now >= end;
        var latest = closed ? end : now;
        var position = Position.Read(request.Query.Cursor, key, latest);
        var cutoff = position?.Cutoff ?? latest;
        if (closed)
        {
            await FreezeAsync(tables, selected, stop);
            if (cutoff < latest)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Period closed. Refresh the final ranking.");
            }
        }
        else
        {
            await ProjectHarvestAsync(tables, selected, cutoff, stop);
        }
        result.Season = key;
        var source = tables.Scores;
        List<BsonDocument> pipeline;
        if (closed)
        {
            result.Frozen = true;
            source = tables.Final;
            pipeline = [new("$match", new BsonDocument("season", key))];
        }
        else
        {
            pipeline = RankPipeline(selected, cutoff);
        }
        var pageSize = request.Query.Limit == 0 ? DefaultPageSize : request.Query.Limit;
        var page = new BsonArray();
        if (position is not null)
        {
            page.Add(new BsonDocument("$match", position.After()));
        }
        page.Add(new BsonDocument("$sort", new BsonDocument("rank", 1)));
        page.Add(new BsonDocument("$limit", pageSize + 1));
        pipeline.Add(new("$facet", new BsonDocument
        {
            { "page", page }, { "mine", new BsonArray { new BsonDocument("$match", new BsonDocument("player", request.Owner)) } }
        }));
        using var cursor = await source.AggregateAsync<BsonDocument>(pipeline.ToArray(),
            new AggregateOptions { AllowDiskUse = true }, stop);
        var batch = await cursor.SingleAsync(stop);
        var rows = batch["page"].AsBsonArray.Select(v => v.AsBsonDocument).Take(pageSize).ToArray();
        var mine = batch["mine"].AsBsonArray.FirstOrDefault()?.AsBsonDocument;
        var players = rows.Select(r => r["player"].AsString).Append(request.Owner).Distinct();
        var names = await storage.Characters.Find(MailFilter.In("playerId", players))
            .Project(new BsonDocument { { "name", 1 }, { "playerId", 1 } }).ToListAsync(stop);
        var display = names.ToDictionary(c => c["playerId"].AsString, DisplayName);
        ActivityRank Row(BsonDocument row) => new()
        {
            Player = row["player"].AsString, Name = display.GetValueOrDefault(row["player"].AsString, row["player"].AsString),
            Rank = row["rank"].ToInt64(), Score = row["score"].AsDecimal128.ToString(), Reward = RewardState(row)
        };

        result.Rows.AddRange(rows.Select(Row));
        if (mine is not null)
        {
            result.Mine = Row(mine);
        }
        if (batch["page"].AsBsonArray.Count > pageSize)
        {
            var last = rows[^1];
            result.NextCursor = string.Create(CultureInfo.InvariantCulture,
                $"{key}|{cutoff}|{last["score"].AsDecimal128}|{last["order"].AsBsonTimestamp.Value}|{last["player"].AsString}");
        }
        return result;
    });

    private static RankReward RewardState(BsonDocument row)
    {
        if (!row.TryGetValue("reward", out var reward))
        {
            return RankReward.PendingClose;
        }
        if (reward.IsBsonNull)
        {
            return RankReward.NoReward;
        }
        return row["sent"].AsBoolean ? RankReward.Mailed : RankReward.PendingMail;
    }

    private static ActivitySeason Describe(BsonDocument row, long now)
    {
        var result = new ActivitySeason
        {
            Key = row["_id"].AsString, Name = row["name"].AsString,
            Start = Millis(row, "start"), End = Millis(row, "end"),
            ItemId = row["item"].AsString, PointsPerUnit = row["rate"].AsInt32
        };
        if (row["frozen"].AsBoolean || now >= result.End)
        {
            result.Phase = ActivityPhase.Closed;
        }
        else if (now >= result.Start)
        {
            result.Phase = ActivityPhase.Open;
        }
        foreach (var value in row["rewards"].AsBsonArray)
        {
            var gift = value.AsBsonDocument;
            result.Rewards.Add(new ActivityGift { ThroughRank = gift["through"].AsInt32,
                ItemId = gift["item"].AsString, Quantity = gift["quantity"].AsInt32 });
        }
        return result;
    }
}
