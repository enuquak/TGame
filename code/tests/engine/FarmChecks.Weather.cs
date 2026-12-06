using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;
using YamlDotNet.RepresentationModel;

internal static partial class FarmChecks
{
    internal static async Task WeatherAsync(TestServices services, CancellationToken stop)
    {
        var standard = TestNodes.LoadConfiguration();
        var config = standard;
        var farm = config.Farm!;
        long dayMs = farm.DayMilliseconds;
        var physical = new Clock { Now = DateTimeOffset.FromUnixTimeMilliseconds(2 * dayMs - 1) };
        var clock = new ServerClock(physical);
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var writes = new FailedWrite(store);
        var persistence = new EntityPersistence(logic, services.Ids, writes);
        var schema = BusinessPropertySchema.Create();
        var players = new PlayerService(logic, entities, schema, persistence, services.Ids);
        var player = await players.CreateAsync(stop);
        Task<FarmResult> Send(FarmCommand command) => logic.InvokeAsync(() => player.ApplyFarmAsync(
            new ApplyFarmCommand { BaseId = player.Id, Command = command }, config, clock, stop), stop);
        var read = new FarmCommand { Operation = FarmOperation.Read };
        var state = await Send(read);
        FarmCommand Change(FarmOperation operation, int plot = 0, string crop = "") => new()
        {
            Operation = operation, Plot = plot, Crop = crop,
            ExpectedRevision = state.Revision, RequestId = services.Ids.GenId()
        };

        if (state.RainingToday || !state.RainingTomorrow || state.Plots.Any(p => p.Watered))
        {
            throw new Exception("换日前应显示今日晴、明日雨，空地干燥。");
        }
        physical.Now = physical.Now.AddMilliseconds(1);
        var other = await players.CreateAsync(stop);
        var otherFarm = await logic.InvokeAsync(() => other.ApplyFarmAsync(
            new ApplyFarmCommand { BaseId = other.Id, Command = read }, config, clock, stop), stop);
        state = await Send(Change(FarmOperation.Claim));
        if (!state.RainingToday ||
            state.RainingTomorrow ||
            state.Plots.Any(p => !p.Watered) ||
            otherFarm.RainingToday != state.RainingToday ||
            otherFarm.RainingTomorrow != state.RainingTomorrow)
        {
            throw new Exception("同世界两名角色应同时见到今日雨、明日晴，空地也湿润。");
        }
        var bean = state.Crops.Single(c => c.GrowthDays == 2 && c.StarterSeeds > 0);
        var plant = Change(FarmOperation.Plant, 1, bean.Id);
        physical.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt - 1);
        writes.Reject = true;
        await Refused(() => Send(plant), StatusCode.Unavailable);
        state = await Send(plant);
        if (!state.Plots[0].Watered || state.Plots[0].Growth != 0)
        {
            throw new Exception($"雨日播种应当即湿润、日界前生长为 0，实际湿润={state.Plots[0].Watered}，生长={state.Plots[0].Growth}。");
        }
        await Refused(() => Send(Change(FarmOperation.Water, 1)), StatusCode.FailedPrecondition);
        if (!state.Equals(await Send(plant)) || state.Crops.Single(c => c.Id == bean.Id).Seeds != bean.Seeds - 1)
        {
            throw new Exception("同号确认播种改变了当日地块或种子。");
        }
        physical.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        state = await Send(read);
        if (state.Plots[0].Watered || state.Plots[0].Growth != 1 || state.Plots[0].Ready)
        {
            throw new Exception("跨日后应当只结算一次雨水，晴日恢复干燥。");
        }
        var water = Change(FarmOperation.Water, 1);
        state = await Send(water);
        if (!state.Plots[0].Watered || state.Plots[0].Growth != 1 || !state.Equals(await Send(water)))
        {
            throw new Exception("晴天手浇和原号确认应只预约一次生长。");
        }
        var radish = state.Crops.Single(c => c.GrowthDays == 1 && c.StarterSeeds > 0);
        state = await Send(Change(FarmOperation.Plant, 2, radish.Id));
        await entities.DestroyAsync(player.Id, stop);
        player = await players.LoadAsync(player.Id, stop);
        // 离线跨过两个雨日，首次操作直接收菜，不要求先打开面板刷新。
        physical.Now = DateTimeOffset.FromUnixTimeMilliseconds(9 * dayMs);
        var harvest = Change(FarmOperation.Harvest, 2);
        state = await Send(harvest);
        if (state.Plots[1].Crop.Length != 0 ||
            state.Crops.Single(c => c.Id == radish.Id).Produce != radish.Yield ||
            state.Plots[0].Growth != bean.GrowthDays ||
            !state.Equals(await Send(harvest)))
        {
            throw new Exception("离线收菜及其重投应只得到一份产物。");
        }

        physical.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        state = await Send(Change(FarmOperation.JarStart, crop: radish.Id));
        if (!state.RainingTomorrow || state.Jar is not { Ready: false } batch || batch.ReadyAt != state.NextDayAt)
        {
            throw new Exception("投缸回执应同时包含明日有雨的预报和次日完工的萝卜。");
        }
        physical.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        state = await Send(read);
        if (!state.RainingToday || !state.Plots[1].Watered || state.Jar is not { Ready: true })
        {
            throw new Exception("同一日界应同时使露地湿润、腌菜可收取。");
        }

        config = ConfigureFarm(node =>
        {
            node.Children["weatherCycle"] = new YamlSequenceNode("雨", "晴", "晴", "雨");
            var longCrop = (YamlMappingNode)node["crops"][bean.Id];
            longCrop.Children["growthDays"] = "1000000000";
        });
        var oldId = services.Ids.GenId();
        await logic.InvokeAsync(async () =>
        {
            var old = new PlayerAttributesState(logic, schema) { SoulId = services.Ids.GenId() };
            old.FarmPlots["1"] = new SavedFarmPlotState(logic, schema) { Crop = bean.Id, WaterCount = 1 };
            old.FarmPlots["2"] = new SavedFarmPlotState(logic, schema) { Crop = bean.Id, WaterCount = 1, GrowthDueAt = 12 * dayMs };
            old.FarmPlots["3"] = new SavedFarmPlotState(logic, schema) { Crop = bean.Id, WaterCount = 1, GrowthDueAt = 4 * dayMs };
            old.FarmPlots["4"] = new SavedFarmPlotState(logic, schema) { Crop = radish.Id };
            await persistence.Open(oldId, Player.ArchiveType, old).SaveAsync(stop);
        }, stop);
        player = await players.LoadAsync(oldId, stop);
        physical.Now = DateTimeOffset.FromUnixTimeMilliseconds(12 * dayMs - 1);
        state = await Send(read);
        if (!state.RainingToday || !state.RainingTomorrow || !GrowthEquals(state, 1, 0, 4, 0))
        {
            throw new Exception("旧地块首次读取应保留原进度，只从可证的上次浇水边界补雨。");
        }
        await entities.DestroyAsync(oldId, stop);
        player = await players.LoadAsync(oldId, stop);
        physical.Now = physical.Now.AddMilliseconds(1);
        state = await Send(read);
        if (!GrowthEquals(state, 2, 1, 5, 1) || !state.Plots[3].Ready || !state.Equals(await Send(read)))
        {
            throw new Exception("读档跨日应补接管当天的雨，原本已手浇的地块只生长一次。");
        }

        await entities.DestroyAsync(oldId, stop);
        // 四天两雨，完整周期之外再跨过“雨、晴”两天。长作物仍未成熟。
        const long cycles = 250_000_000;
        clock.ApplyOffset(TimeSpan.FromMilliseconds((4 * cycles + 2) * dayMs));
        player = await players.LoadAsync(oldId, stop);
        state = await Send(read);
        if (state.RainingToday ||
            !state.RainingTomorrow ||
            !GrowthEquals(state, 500_000_003, 500_000_002, 500_000_006, 1) ||
            !state.Plots[3].Ready ||
            !state.Equals(await Send(read)))
        {
            throw new Exception("GM 快进后应按完整周期和余下的雨日补长，成熟封顶，反复读取进度一致。");
        }

        config = standard;
        clock.ApplyOffset(TimeSpan.FromTicks(DateTime.MaxValue.Ticks));
        state = await Send(read);
        if (state.ServerNow != DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ||
            !GrowthEquals(state, bean.GrowthDays, bean.GrowthDays, bean.GrowthDays, radish.GrowthDays))
        {
            throw new Exception("GM 到达日历上限时，旧档中超过当前成熟天数的进度也应封顶显示。");
        }
    }

    private static bool GrowthEquals(FarmResult farm, params int[] growth) =>
        farm.Plots.Select(plot => plot.Growth).SequenceEqual(growth);
}
