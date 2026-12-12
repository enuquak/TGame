using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame;
using TGame.Business;
using TGame.Server.Logic;

internal static class HomesteadChecks
{
    internal static async Task RunMongoAsync(int port, CancellationToken stop)
    {
        using var client = new MongoClient($"mongodb://127.0.0.1:{port}/?serverSelectionTimeoutMS=2000");
        var database = client.GetDatabase("homestead_check");
        await RunAsync(stop, (cmd, token) => database.RunCommandAsync<BsonDocument>(cmd, cancellationToken: token));
    }

    internal static async Task RunAsync(CancellationToken stop,
        Func<BsonDocument, CancellationToken, Task<BsonDocument>>? execute = null)
    {
        var config = TestNodes.LoadConfiguration();
        execute ??= new MemoryArchiveCommands().ExecuteAsync;
        var clock = new Clock();
        await CheckMigrationAsync(config, execute, stop);
        var owner = "101";
        Task<LandView> Use(LandCommand command, string actor = "101") => SendAsync(new ChangeLand
        {
            Owner = owner, Actor = actor, Command = command
        });
        async Task<LandView> SendAsync(ChangeLand request)
        {
            // 每个命令都重开存储，避免由内存状态伪造恢复。
            using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), config.EntityStorage!.CollectionName, execute);
            return await store.LandAsync(request, config, clock, stop);
        }
        var till = new LandCommand { X = 1, Action = LandAction.Till, RequestId = "till" };
        await Reject(StatusCode.PermissionDenied, () => Use(till, "102"));
        await Reject(StatusCode.FailedPrecondition, () => Use(new LandCommand { Action = LandAction.Pave, RequestId = "door" }));
        var land = await Use(till);
        if (land.Tiles.Single().Ground != Ground.Soil || land.Revision != 1 || !land.Equals(await Use(till)))
        {
            throw new Exception("开垦重放修改了同一格或未保存。");
        }
        await Reject(StatusCode.Aborted, () => Use(new LandCommand { X = 1, Action = LandAction.Clear, RequestId = "old" }));
        LandCommand Act(LandAction action) => new()
        {
            Action = action, X = 1, RequestId = action.ToString(), Revision = land.Revision
        };
        var member = Act(LandAction.AddMember);
        member.Member = "102";
        land = await Use(member);
        await Reject(StatusCode.PermissionDenied, () => Use(Act(LandAction.Clear), member.Member));
        var inspect = new LandCommand { Action = LandAction.Inspect };
        if ((await Use(inspect, "103")).Crops.Count != 0 || !(await Use(inspect, member.Member)).CanWork)
        {
            throw new Exception("普通好友不能读公仓，受邀成员应可共耕。");
        }
        var plant = Act(LandAction.Plant);
        plant.Crop = "river_radish";
        land = await Use(plant);
        await Reject(StatusCode.FailedPrecondition, () => Use(Act(LandAction.Clear)));
        land = await Use(Act(LandAction.Water), member.Member);
        await Reject(StatusCode.FailedPrecondition, () => Use(Act(LandAction.Harvest)));
        clock.Now = clock.Now.AddSeconds(config.Farm!.DaySeconds);
        var harvest = Act(LandAction.Harvest);
        land = await Use(harvest);
        if (land.Crops.Single(c => c.Crop == plant.Crop).Produce != 1 || !land.Equals(await Use(harvest)))
        {
            throw new Exception("离线成长或重投收获未按公仓结算。");
        }
        async Task<bool> TryPave(string actor, int x)
        {
            var paving = Act(LandAction.Pave);
            paving.X = x;
            try
            {
                await Use(paving, actor);
                return true;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Aborted)
            {
                return false;
            }
        }
        var outcomes = await Task.WhenAll(TryPave(owner, -1), TryPave(member.Member, -2));
        land = await Use(inspect);
        if (outcomes.Count(won => won) != 1 || land.Tiles.Count != 2)
        {
            throw new Exception("两个玩家从同一版本提交时只能有一项成功。");
        }
        var undo = Act(LandAction.Clear);
        undo.X = land.Tiles.Single(t => t.X < 0).X;
        land = await Use(undo);

        var revoke = Act(LandAction.RemoveMember);
        revoke.Member = member.Member;
        land = await Use(revoke);
        await Reject(StatusCode.PermissionDenied, () => Use(Act(LandAction.Till), member.Member));
        var clear = Act(LandAction.Clear);
        land = await Use(clear);
        if (land.Tiles.Count != 0)
        {
            throw new Exception("清除地块应恢复静态底图。");
        }

        land = await Use(Act(LandAction.PlaceJar));
        var start = Act(LandAction.StartJar);
        start.Crop = plant.Crop;
        land = await Use(start);
        if (land.Crops.Single(c => c.Crop == plant.Crop).Produce != 0 || !land.Equals(await Use(start)))
        {
            throw new Exception("重投加工不得重复扣料。");
        }
        await Reject(StatusCode.FailedPrecondition, () => Use(Act(LandAction.Clear)));
        await Reject(StatusCode.FailedPrecondition, () => Use(Act(LandAction.CollectJar)));
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(land.Tiles.Single().Jar.ReadyAt);
        var collect = Act(LandAction.CollectJar);
        land = await Use(collect);
        if (land.Recipes.Single(r => r.Crop == plant.Crop).Stock != 1 ||
            land.Tiles.Single().Jar != null ||
            !land.Equals(await Use(collect)))
        {
            throw new Exception("跨日加工应只入仓一次，并释放设备。");
        }

        var season = config.Farm.SeasonDays;
        var plot = Act(LandAction.Till);
        plot.X = 2;
        land = await Use(plot);
        plant = Act(LandAction.Plant);
        plant.X = plot.X;
        plant.Crop = "green_bean";
        land = await Use(plant);
        clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(3 * config.Farm.DaySeconds);
        var tower = Act(LandAction.BuildTower);
        tower.X = 3;
        land = await Use(tower);
        if (!land.Tiles.Single(t => t.X == plot.X).Watered ||
            land.Recipes.Single(r => r.ProductItem == land.Tower.Material).Stock != 0 ||
            !land.Equals(await Use(tower)))
        {
            throw new Exception("建造水塔应只扣一份材料，并自动浇灌相邻土地。");
        }
        tower = Act(LandAction.BuildTower);
        tower.X = 4;
        tower.RequestId = "another";
        await Reject(StatusCode.FailedPrecondition, () => Use(tower));
        clock.Now = clock.Now.AddSeconds(config.Farm.DaySeconds);
        clear = Act(LandAction.Clear);
        clear.X = 3;
        land = await Use(clear);
        var bean = land.Tiles.Single(t => t.X == plot.X);
        if (bean.Growth != 2 || bean.Watered)
        {
            throw new Exception("拆除水塔不能撤销已经完成的跨日灌溉。");
        }
        harvest = Act(LandAction.Harvest);
        harvest.X = plot.X;
        land = await Use(harvest);
        plant = Act(LandAction.Plant);
        plant.X = plot.X;
        plant.Crop = "green_bean";
        land = await Use(plant);
        foreach (var (index, name) in new[] { (1, "夏"), (2, "秋"), (3, "冬"), (4000, "春") })
        {
            clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(index * season * config.Farm.DaySeconds);
            var view = await Use(inspect);
            if (view.Calendar != $"{name}季 1 日" || view.Revision != land.Revision)
            {
                throw new Exception("只读跨季不应改变农场版本。");
            }
        }
        if ((await Use(inspect)).Tiles.Single(t => t.X == plot.X).Growth != config.Farm.Crops[plant.Crop].GrowthDays)
        {
            throw new Exception("长期离线只补算到作物成熟。");
        }
    }

    private static async Task CheckMigrationAsync(ServerConfiguration config,
        Func<BsonDocument, CancellationToken, Task<BsonDocument>> execute, CancellationToken stop)
    {
        const string owner = "207";
        var collection = config.EntityStorage!.CollectionName;
        var tile = new LandTile { X = 1, Ground = Ground.Path };
        var command = new LandCommand { X = 1, Action = LandAction.Pave, RequestId = "legacy" };
        var old = new BsonDocument
        {
            { "revision", 1L }, { "request", command.RequestId }, { "command", command.ToByteArray() },
            { "tiles", new BsonArray { new BsonBinaryData(tile.ToByteArray()) } }
        };
        await execute(new BsonDocument
        {
            { "findAndModify", collection }, { "query", new BsonDocument("_id", $"homestead/{owner}") },
            { "upsert", true }, { "update", new BsonDocument("$set", old) }, { "new", true }
        }, stop);
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, execute);
        Task<MongoEntityArchiveStore.FarmReport> Inspect(long? revision) =>
            store.InspectFarmAsync(owner, config.Farm!, revision, stop);
        var preview = await Inspect(null);
        if (!preview.NeedsMigration || preview.Revision != 1 || preview.Tiles != 1)
        {
            throw new Exception("未识别旧地表。");
        }
        await Reject(StatusCode.Aborted, () => Inspect(2));
        var saved = await Inspect(preview.Revision);
        var replay = await Inspect(preview.Revision);
        var view = await store.LandAsync(new ChangeLand { Owner = owner, Actor = owner, Command = command }, config, new Clock(), stop);
        if (!saved.Migrated ||
            replay.Migrated ||
            replay.Revision != 2 ||
            view.Revision != 2 ||
            !tile.Equals(view.Tiles.Single()))
        {
            throw new Exception("升级没有保留地表和原始回执，或重复写入了存档。");
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task Reject(StatusCode status, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RpcException error) when (error.StatusCode == status)
        {
            return;
        }
        throw new Exception($"应当拒绝为 {status}。");
    }
}
