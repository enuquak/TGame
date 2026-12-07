using System.Globalization;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Transport;
using YamlDotNet.RepresentationModel;

internal static partial class FarmChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(20);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FailedWrite(IEntityArchiveStore store) : IEntityArchiveStore
    {
        internal bool Reject { get; set; }
        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) => store.ReadAsync(request, stop);
        public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            if (Reject && (request.Fields.ContainsKey(PlayerAttributes.FarmFingerprintFieldNumber) ||
                request.Fields.ContainsKey(PlayerAttributes.VillageOrderFieldNumber) ||
                request.Fields.ContainsKey(PlayerAttributes.GuideGiftRequestFieldNumber) ||
                request.Fields.ContainsKey(PlayerAttributes.FairEntryFieldNumber)) &&
                request.Fields.ContainsKey(PlayerAttributes.InventoryFieldNumber))
            {
                Reject = false;
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟归档暂不可用"));
            }
            return store.WriteAsync(request, stop);
        }
    }

    private static ServerConfiguration ConfigureFarm(Action<YamlMappingNode> configure, FarmOptions? removeJarFrom = null)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "config");
        var temp = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"farm-config-{Guid.NewGuid():N}"));
        try
        {
            foreach (var file in Directory.GetFiles(source, "*.yaml"))
            {
                File.Copy(file, Path.Combine(temp.FullName, Path.GetFileName(file)));
            }
            EditFarmYaml(temp.FullName, configure);
            if (removeJarFrom != null)
            {
                RemoveJarConfiguration(temp.FullName, removeJarFrom);
            }
            return ServerConfiguration.Load(Path.Combine(temp.FullName, ServerConfiguration.FileName));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    internal static void EditFarmYaml(string directory, Action<YamlMappingNode> configure)
    {
        var yaml = new YamlStream();
        var path = Path.Combine(directory, "farm.yaml");
        using (var reader = File.OpenText(path))
        {
            yaml.Load(reader);
        }
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        configure((YamlMappingNode)root["farm"]);
        using var writer = File.CreateText(path);
        yaml.Save(writer, assignAnchors: false);
    }

    private static ServerConfiguration LongerDays(FarmOptions farm, bool omitJar = false) => ConfigureFarm(node =>
    {
        node.Children.Remove("weatherCycle");
        node.Children["daySeconds"] = (farm.DaySeconds * 1000).ToString(CultureInfo.InvariantCulture);
        foreach (var (id, crop) in farm.Crops)
        {
            var entry = (YamlMappingNode)node["crops"][id];
            entry.Children["shipPrice"] = (crop.ShipPrice + 1000).ToString(CultureInfo.InvariantCulture);
        }
    }, omitJar ? farm : null);

    private static async Task Refused(Func<Task> operation, StatusCode status)
    {
        try
        {
            await operation();
        }
        catch (RpcException ex) when (ex.StatusCode == status)
        {
            return;
        }
        throw new Exception($"Expected {status}.");
    }

    internal static async Task RunAsync(TestServices services, string mode, CancellationToken stop,
        Func<MongoDB.Bson.BsonDocument, CancellationToken, Task<MongoDB.Bson.BsonDocument>>? execute = null,
        MongoAccountStore? mailbox = null)
    {
        var config = mode == "--village-orders" ? TestNodes.LoadConfiguration() :
            ConfigureFarm(node => node.Children.Remove("weatherCycle"));
        var farm = config.Farm!;
        var clock = new Clock();
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var mongo = new MemoryArchiveCommands();
        execute ??= mongo.ExecuteAsync;
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, execute);
        var writes = new FailedWrite(store);
        var persistence = new EntityPersistence(logic, services.Ids, writes);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var methods = new EntityMethods();
        FarmProtocol.Bind(methods, config, clock);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var initialPlayer = await players.CreateAsync(stop);
        if (mode == "--village-orders")
        {
            GuideGiftProtocol.Bind(methods, config, clock);
            await CheckVillageOrdersAsync(config, clock, writes, logic, players, entities, calls, initialPlayer, stop);
            return;
        }
        var id = initialPlayer.Id;
        Task<FarmResult> Send(FarmCommand cmd) => calls.CallAsync<FarmResult>(id,
            new ApplyFarmCommand { BaseId = id, Command = cmd }, stop);
        var read = new FarmCommand { Operation = FarmOperation.Read };
        var state = await Send(read);
        if (state.RainingToday || state.RainingTomorrow)
        {
            throw new Exception("未配置天气的菜圃应持续晴天。");
        }
        FarmCommand Change(FarmOperation op, int plot = 0, string crop = "") => new()
        {
            RequestId = services.Ids.GenId(), ExpectedRevision = state.Revision, Operation = op, Plot = plot, Crop = crop
        };

        if (mode == "--yard-visits")
        {
            await CheckYardHelpAsync(config, clock, logic, players, entities, initialPlayer, Send, stop);
            await PrivateChallengeChecks.RunAsync(services, stop, yard: true);
            return;
        }
        if (mode == "--harvest-fair")
        {
            await CheckFairAsync(config, clock, writes, logic, players, entities, initialPlayer, store, execute, mailbox, services.Log, stop);
            return;
        }
        if (mode == "--guide-gifts")
        {
            if (!state.Meals.Any(m => m.Recipe == "bridgekeeper_fish_soup" && !m.Unlocked))
            {
                throw new Exception("守桥人鱼汤应作为带钥匙的食谱出现。");
            }
            await CheckGuideAsync(config, clock, writes, logic, players, entities, initialPlayer, stop);
            return;
        }
        if (mode == "--cooking-meal")
        {
            await CheckCookingAsync(services, config, clock, writes, logic, entities, calls, players, initialPlayer, Send, stop);
            return;
        }

        if (mode == "--chicken-coop")
        {
            await CheckCoopAsync();
            return;
        }

        async Task CheckCoopAsync()
        {
            var build = Change(FarmOperation.BuildCoop);
            await Refused(() => Send(build), StatusCode.FailedPrecondition);
            var player = initialPlayer;
            async Task Supply(string item, int quantity)
            {
                await logic.InvokeAsync(() => player.ApplyMarketAsync(new MarketAsset
                {
                    Owner = id, Item = item, Delta = quantity, Receipt = services.Ids.GenId()
                }, stop), stop);
            }
            await Supply("wood", 3);
            await Supply("coin", 5);
            await Supply("grass", 1);
            writes.Reject = true;
            await Refused(() => Send(build), StatusCode.Unavailable);
            state = await Send(build);
            await Refused(() => Send(Change(FarmOperation.BuildCoop)), StatusCode.FailedPrecondition);
            state = await Send(Change(FarmOperation.FeedChicken));
            await Refused(() => Send(Change(FarmOperation.CollectEgg)), StatusCode.FailedPrecondition);
            await entities.DestroyAsync(id, stop);
            clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt + farm.DayMilliseconds * 4);
            player = await players.LoadAsync(id, stop);
            var collect = Change(FarmOperation.CollectEgg);
            writes.Reject = true;
            await Refused(() => Send(collect), StatusCode.Unavailable);
            state = await Send(collect);
            await Send(collect);
            await Refused(() => Send(Change(FarmOperation.CollectEgg)), StatusCode.FailedPrecondition);
            var bag = await logic.InvokeAsync(() => player.ReadInventoryAsync(id, config, stop, clock), stop);
            if (bag.Items.Single(i => i.ItemId == "egg").Quantity != 1 ||
                bag.Items.Any(i => i.ItemId is "wood" or "coin" or "grass" && i.Quantity != 0))
            {
                throw new Exception("建舍、喂养、归档重试后的背包数量错误。");
            }
            var otherPlayer = await players.CreateAsync(stop);
            await Refused(() => calls.CallAsync<FarmResult>(otherPlayer.Id, new ApplyFarmCommand
            {
                BaseId = otherPlayer.Id, Command = new FarmCommand
                {
                    Operation = FarmOperation.FeedChicken, ExpectedRevision = 1, RequestId = "isolated"
                }
            }, stop), StatusCode.FailedPrecondition);
        }

        var starter = state.Crops.First(c => c.StarterSeeds > 0 && c.GrowthDays == 1);
        var claim = Change(FarmOperation.Claim);
        writes.Reject = true;
        await Refused(() => Send(claim), StatusCode.Unavailable);
        state = await Send(claim);
        var retry = await Send(claim);
        if (!state.Equals(retry) || !state.StarterClaimed || state.Crops.Single(c => c.Id == starter.Id).Seeds != starter.StarterSeeds)
        {
            throw new Exception("领种归档重试改变了种子余额或版本。");
        }
        var conflict = claim.Clone();
        conflict.Operation = FarmOperation.Water;
        conflict.Plot = 1;
        await Refused(() => Send(conflict), StatusCode.AlreadyExists);
        await Refused(() => Send(Change(FarmOperation.Claim)), StatusCode.FailedPrecondition);
        await Refused(() => Send(Change(FarmOperation.Plant, farm.PlotCount + 1, starter.Id)), StatusCode.InvalidArgument);
        state = await Send(Change(FarmOperation.Plant, 1, starter.Id));
        await Refused(() => Send(claim), StatusCode.Aborted);
        clock.Now = clock.Now.AddSeconds(farm.DaySeconds * 3L);
        if ((await Send(read)).Plots[0].Growth != 0)
        {
            throw new Exception("未浇水的田地跨日生长。");
        }
        state = await Send(Change(FarmOperation.Water, 1));
        await Refused(() => Send(Change(FarmOperation.Water, 1)), StatusCode.FailedPrecondition);
        await Refused(() => Send(Change(FarmOperation.Harvest, 1)), StatusCode.FailedPrecondition);
        await entities.DestroyAsync(id, stop);
        var restored = await players.LoadAsync(id, stop);
        var changed = LongerDays(farm, omitJar: mode == "--farm-jar");
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt - 1);
        Task<FarmResult> ChangedDayRead() => logic.InvokeAsync(() =>
            restored.ApplyFarmAsync(new ApplyFarmCommand { BaseId = id, Command = read }, changed, clock, stop), stop);
        if ((await ChangedDayRead()).Plots[0].Ready)
        {
            throw new Exception("原定日界前不能成熟。");
        }
        clock.Now = clock.Now.AddMilliseconds(1);
        if (!(await ChangedDayRead()).Plots[0].Ready)
        {
            throw new Exception("调整日长后仍须按原定 UTC 边界成熟。");
        }
        clock.Now = clock.Now.AddSeconds(farm.DaySeconds * 5L);
        state = await Send(read);
        if (!state.Plots[0].Ready || state.Plots[0].Watered || state.Plots[0].Growth != 1)
        {
            throw new Exception("离线多日应只结算一次已浇水的生长。");
        }
        state = await Send(Change(FarmOperation.Harvest, 1));
        var harvested = state.Crops.Single(c => c.Id == starter.Id);
        if (state.Plots[0].Crop.Length != 0 || harvested.Produce != starter.Yield || harvested.Seeds != starter.StarterSeeds - 1)
        {
            throw new Exception("收获后地块、种子或产物余额错误。");
        }
        if (mode == "--farm-jar")
        {
            await CheckJarAsync(id, state, starter, clock, writes, logic, players, entities, changed, Send, stop);
        }
        if (mode == "--farm-shipping")
        {
            await CheckTradeAsync(id, config, changed, state, starter, clock, writes, logic, players, entities, Send, stop);
        }
        var other = await players.CreateAsync(stop);
        var separate = await calls.CallAsync<FarmResult>(other.Id, new ApplyFarmCommand { BaseId = other.Id, Command = read }, stop);
        if (separate.StarterClaimed || separate.Plots.Any(p => p.Crop.Length != 0))
        {
            throw new Exception("私人菜圃串档。");
        }
    }
}
