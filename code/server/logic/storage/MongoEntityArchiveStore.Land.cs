using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    // 院子实例回收后仍可按稳定的角色 ID 还原地表。静态地图不写入存档。
    internal async Task<LandView> LandAsync(ChangeLand request, ServerConfiguration config, CancellationToken stop)
    {
        if (!IdText.IsValid(request.Owner) || request.Actor != request.Owner)
        {
            throw Error(StatusCode.PermissionDenied, "仅主人可以规划院子。");
        }
        var command = request.Command ?? throw Error(StatusCode.InvalidArgument, "缺少土地指令。");
        var key = $"homestead/{request.Owner}";
        while (true)
        {
            var row = await FindDocumentAsync(collection, key, stop);
            var revision = row?["revision"].ToInt64() ?? 0;
            var view = new LandView { Owner = request.Owner, Revision = revision };
            if (row != null)
            {
                foreach (var tile in row["tiles"].AsBsonArray)
                {
                    view.Tiles.Add(LandTile.Parser.ParseFrom(tile.AsByteArray));
                }
            }
            if (command.Action == LandAction.Inspect)
            {
                return view;
            }
            if (string.IsNullOrWhiteSpace(command.RequestId) || command.RequestId.Length > 128)
            {
                throw Error(StatusCode.InvalidArgument, "需要有效的请求号。");
            }
            if (row != null && row["request"].AsString == command.RequestId)
            {
                if (!LandCommand.Parser.ParseFrom(row["command"].AsByteArray).Equals(command))
                {
                    throw Error(StatusCode.AlreadyExists, "请求号已经用于其他操作。");
                }
                return view;
            }
            if (command.Revision != revision)
            {
                throw Error(StatusCode.Aborted, "土地已变化，请刷新。");
            }

            ChangeTile(view, config, command);
            var fields = new BsonDocument
            {
                { "request", command.RequestId }, { "command", new BsonBinaryData(command.ToByteArray()) },
                { "tiles", new BsonArray(view.Tiles.Select(tile => new BsonBinaryData(tile.ToByteArray()))) }
            };
            if (await WriteRevisionAsync(key, revision, fields, stop))
            {
                view.Revision++;
                return view;
            }
        }
    }

    private static void ChangeTile(LandView view, ServerConfiguration config, LandCommand command)
    {
        var cell = new GridCell(command.X, command.Y);
        var scene = config.FarmYard;
        if (scene?.Yard is not { } yard ||
            !yard.Contains(cell) ||
            yard.Plots.Contains(cell) ||
            scene.TravelPoint == cell ||
            scene.BlockedCells.Contains(cell))
        {
            throw Error(StatusCode.FailedPrecondition, "院门、原有田地和院外不能改造。");
        }

        var previous = view.Tiles.SingleOrDefault(tile => tile.X == cell.X && tile.Y == cell.Y);
        if (command.Action == LandAction.Clear && previous != null)
        {
            view.Tiles.Remove(previous);
            return;
        }
        if (previous != null || command.Action is not (LandAction.Till or LandAction.Pave))
        {
            throw Error(StatusCode.FailedPrecondition, "只能开垦或铺设空地，清理已有地块。");
        }
        var ground = command.Action == LandAction.Till ? Ground.Soil : Ground.Path;
        view.Tiles.Add(new LandTile { X = cell.X, Y = cell.Y, Ground = ground });
    }
}
