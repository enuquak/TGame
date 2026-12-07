using System.Text.Json;
using MongoDB.Bson;
using TGame.Business;
using TGame.Business.Properties;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    private const string FairDue = "fairDueAt";

    internal Task RunFairMaintenanceAsync(MongoAccountStore mail, GameLog log, string role, ServerClock clock,
        CancellationToken stop) => ActivityMaintenance.RunAsync(
            token => MaintainFairsAsync(clock, mail.DeliverFairPrizeAsync, token), log, role, clock, stop);

    internal async Task MaintainFairsAsync(TimeProvider clock, Func<string, GameLetter, CancellationToken, Task> deliver,
        CancellationToken stop)
    {
        // 只查实际存在的展台。旧存档没有截止字段，首次扫描从原榜补入。
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var filter = new BsonDocument
        {
            { "_id", new BsonRegularExpression("^harvest-fair/") },
            { "$or", new BsonArray
                {
                    new BsonDocument(FairDue, new BsonDocument("$exists", false)),
                    new BsonDocument(FairDue, new BsonDocument("$lte", now))
                }
            }
        };
        var response = await ExecuteAsync(new BsonDocument
        {
            { "find", collection }, { "filter", filter }, { "limit", 16 }, { "singleBatch", true },
            { "readConcern", new BsonDocument("level", "majority") }
        }, stop);
        foreach (var value in response["cursor"]["firstBatch"].AsBsonArray)
        {
            var row = value.AsBsonDocument;
            var key = row["_id"].AsString;
            var revision = row["revision"].ToInt64();
            var board = FairBoard.Parser.ParseFrom(row["board"].AsByteArray);
            // 只有升级前已封的榜可能有人通过旧面板领过币。保留无截止字段直到投递全部完成。
            bool legacyPayout = board.Frozen && !row.Contains(FairDue);
            if (!board.Frozen)
            {
                board.Frozen = now >= board.CloseAt;
                bool empty = board.Entries.Count == 0;
                if (!await WriteFairBoardAsync(key, revision, board, empty, stop) || !board.Frozen || empty)
                {
                    continue;
                }
                revision++;
            }
            for (int i = 0; i < board.Entries.Count; i++)
            {
                var entry = board.Entries[i];
                if (legacyPayout && await AlreadyPaidLegacyPrizeAsync(entry.Owner, board.StartAt, stop))
                {
                    continue;
                }
                var letter = new GameLetter
                {
                    Id = FormattableString.Invariant($"harvest-fair/{board.StartAt}/{entry.Owner}"),
                    Subject = "丰收集市参展奖励", Body = $"本届第 {i + 1} 名，{entry.Name}获得 {entry.Points} 分。",
                    ItemId = board.Currency, Quantity = i == 0 ? board.FirstPrize : board.EntryPrize
                };
                await deliver(entry.Owner, letter, stop);
            }
            await WriteFairBoardAsync(key, revision, board, true, stop);
        }
    }

    private async Task<bool> AlreadyPaidLegacyPrizeAsync(string owner, long start, CancellationToken stop)
    {
        var record = await ReadAsync(new TGame.Transport.ArchiveRead { EntityId = owner, EntityType = Player.ArchiveType }, stop);
        if (record.Fields.TryGetValue(PlayerAttributes.FairLegacyPaidThroughFieldNumber, out var cutoff))
        {
            return start <= JsonSerializer.Deserialize<long>(cutoff.Span);
        }
        if (!record.Fields.TryGetValue(PlayerAttributes.FairEntryFieldNumber, out var raw))
        {
            return true;
        }
        using var json = JsonDocument.Parse(raw.Memory);
        var entry = json.RootElement;
        var last = entry.GetProperty(FieldKey(SavedFairEntry.StartAtFieldNumber)).GetInt64();
        var wasPaid = entry.TryGetProperty(FieldKey(SavedFairEntry.PaidFieldNumber), out var paid) && paid.GetBoolean();
        return start <= Player.LegacyPaidThrough(last, wasPaid);

        static string FieldKey(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
