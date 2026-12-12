using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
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
            var state = row == null ? Homestead.Create(config.Farm!) : HomesteadState.Parser.ParseFrom(row["farm"].AsByteArray);
            var farm = new Homestead(request.Owner, config, state);
            farm.Advance(clock.GetUtcNow());
            if (!farm.Apply(request, revision))
            {
                return farm.View(revision, request.Actor);
            }
            var fields = new BsonDocument("farm", new BsonBinaryData(state.ToByteArray()));
            if (await WriteRevisionAsync(key, revision, fields, stop))
            {
                return farm.View(revision + 1, request.Actor);
            }
        }
    }
}
