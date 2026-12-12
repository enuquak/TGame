using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    internal sealed record FarmReport(string Owner, long Revision, bool NeedsMigration, bool Migrated,
        int Tiles, int Helpers, int Batches, IReadOnlyDictionary<string, long> Stock);

    // 检查只读。显式升级以管理员刚查看的版本为条件，绝不覆盖在线操作。
    internal async Task<FarmReport> InspectFarmAsync(string owner, FarmOptions options, long? migrateRevision, CancellationToken stop)
    {
        if (!IdText.IsValid(owner))
        {
            throw Error(StatusCode.InvalidArgument, "院主编号无效。");
        }
        var key = $"homestead/{owner}";
        var row = await FindDocumentAsync(collection, key, stop) ?? throw Error(StatusCode.NotFound, "尚未建立农场。");
        var revision = row["revision"].ToInt64();
        var legacy = !row.Contains("farm");
        var state = ReadFarm(row, owner, options);
        var migrated = legacy && migrateRevision != null;
        if (migrated)
        {
            if (revision != migrateRevision || !await SaveFarmAsync(key, revision, state, legacy, stop))
            {
                throw Error(StatusCode.Aborted, "存档已变化，请重新检查。");
            }
            revision++;
        }
        return new FarmReport(owner, revision, legacy && !migrated, migrated, state.Tiles.Count,
            state.Helpers.Count, state.Tiles.Count(tile => tile.Jar != null), state.Stock);
    }

    private static HomesteadState ReadFarm(BsonDocument row, string owner, FarmOptions options)
    {
        if (row.TryGetValue("farm", out var data))
        {
            return HomesteadState.Parser.ParseFrom(data.AsByteArray);
        }

        // 早期小院只存地表和院主最后一次操作。保留回执，避免升级后重放旧请求。
        var state = Homestead.Create(options);
        foreach (var tile in row["tiles"].AsBsonArray)
        {
            state.Tiles.Add(LandTile.Parser.ParseFrom(tile.AsByteArray));
        }
        var command = LandCommand.Parser.ParseFrom(row["command"].AsByteArray);
        if (command.RequestId != row["request"].AsString)
        {
            throw Error(StatusCode.DataLoss, "旧地表请求号与回执不匹配。");
        }
        state.Last = new ChangeLand { Owner = owner, Actor = owner, Command = command };
        return state;
    }

    private Task<bool> SaveFarmAsync(string key, long revision, HomesteadState state, bool legacy, CancellationToken stop)
    {
        var fields = new BsonDocument("farm", new BsonBinaryData(state.ToByteArray()));
        var unset = legacy ? new BsonDocument { { "tiles", 1 }, { "command", 1 }, { "request", 1 } } : null;
        return WriteRevisionAsync(key, revision, fields, stop, unset);
    }

    // 每个院主一座共耕农场。场景可随时回收，整座农场按版本原子保存。
    internal async Task<LandView> LandAsync(ChangeLand request, ServerConfiguration config, TimeProvider clock, CancellationToken stop)
    {
        if (!IdText.IsValid(request.Owner) || !IdText.IsValid(request.Actor))
        {
            throw Error(StatusCode.InvalidArgument, "农场身份无效。");
        }
        var key = $"homestead/{request.Owner}";
        while (true)
        {
            var row = await FindDocumentAsync(collection, key, stop);
            var revision = row?["revision"].ToInt64() ?? 0;
            var state = row == null ? Homestead.Create(config.Farm!) : ReadFarm(row, request.Owner, config.Farm!);
            var farm = new Homestead(request.Owner, config, state);
            farm.Advance(clock.GetUtcNow());
            if (!farm.Apply(request, revision))
            {
                return farm.View(revision, request.Actor);
            }
            var legacy = row != null && !row.Contains("farm");
            if (await SaveFarmAsync(key, revision, state, legacy, stop))
            {
                return farm.View(revision + 1, request.Actor);
            }
        }
    }
}
