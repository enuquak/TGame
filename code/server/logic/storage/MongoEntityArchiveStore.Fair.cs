using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    // 展台共用 DBMgr 的多数确认和集合。非数字主键与实体存档键空间互斥。
    internal async Task<FairBoard> FairBoardAsync(FairBoardCommand cmd, ServerConfiguration config,
        TimeProvider clock, CancellationToken stop)
    {
        var farm = config.Farm!;
        var fair = farm.Fair!;
        var key = FormattableString.Invariant($"harvest-fair/{cmd.StartAt}");
        while (true)
        {
            var saved = await FindDocumentAsync(collection, key, stop);
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            long day = farm.GameDayAt(now);
            var current = (day - day % fair.CycleDays) * farm.DayMilliseconds;
            if (cmd.StartAt < 0 || cmd.StartAt > current)
            {
                throw Error(StatusCode.InvalidArgument, "集市期号超出范围。");
            }
            // 空展台也必须写入截止状态。否则跨届公示后，在途的首次 upsert 仍可能成功。
            var board = saved == null ? new FairBoard
            {
                StartAt = cmd.StartAt, CloseAt = cmd.StartAt + (long)fair.OpenDays * farm.DayMilliseconds,
                FirstPrize = fair.FirstPrize, EntryPrize = fair.EntryPrize, Currency = config.MarketCurrency
            } : FairBoard.Parser.ParseFrom(saved["board"].AsByteArray);

            bool changed = false;
            if (!board.Frozen && (now >= board.CloseAt || current > board.StartAt))
            {
                board.Frozen = true;
                changed = true;
            }
            if (!board.Frozen && cmd.Item.Length > 0 && board.Entries.Count < fair.Capacity &&
                !board.Entries.Any(e => e.Owner == cmd.Owner) && fair.Exhibits.TryGetValue(cmd.Item, out var points))
            {
                board.Entries.Add(new FairExhibit
                {
                    Owner = cmd.Owner, Item = cmd.Item, Name = config.Items[cmd.Item], Points = points, Receipt = cmd.RequestId
                });
                var ranked = board.Entries.OrderByDescending(e => e.Points).ThenBy(e => e.Owner.Length)
                    .ThenBy(e => e.Owner, StringComparer.Ordinal).ToArray();
                board.Entries.Clear();
                board.Entries.Add(ranked);
                changed = true;
            }
            if (!changed)
            {
                return board;
            }

            long revision = saved?.GetValue("revision").ToInt64() ?? 0;
            if (await WriteFairBoardAsync(key, revision, board, board.Entries.Count == 0, stop))
            {
                return board;
            }
        }
    }

    private Task<bool> WriteFairBoardAsync(string key, long revision, FairBoard board, bool done, CancellationToken stop)
    {
        var fields = new BsonDocument
        {
            { "board", new BsonBinaryData(board.ToByteArray()) },
            { FairDue, done ? long.MaxValue : board.CloseAt }
        };
        return WriteRevisionAsync(key, revision, fields, stop);
    }

    private async Task<bool> WriteRevisionAsync(string key, long revision, BsonDocument fields, CancellationToken stop,
        BsonDocument? unset = null)
    {
        fields.Add("revision", checked(revision + 1));
        var update = new BsonDocument("$set", fields);
        if (unset != null)
        {
            update.Add("$unset", unset);
        }
        var write = new BsonDocument
        {
            { "findAndModify", collection },
            { "query", new BsonDocument { { "_id", key }, { "revision", revision } } },
            { "update", update },
            { "upsert", revision == 0 }, { "new", true }, { "writeConcern", MajorityWriteConcern }
        };
        try
        {
            var ack = await ExecuteAsync(write, stop);
            return ack.GetValue("value", BsonNull.Value).IsBsonDocument;
        }
        catch (MongoCommandException error) when (revision == 0 && error.Code == DuplicateKey)
        {
            return false;
        }
    }
}
