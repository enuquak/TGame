using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using YamlDotNet.RepresentationModel;

internal static partial class FarmChecks
{
    private static void RemoveJarConfiguration(string directory, FarmOptions farm)
    {
        // 这个旧目录也早于使用腌萝卜的码头收集板。
        File.WriteAllText(Path.Combine(directory, "dock.yaml"), "{}");
        RemoveKeys("farm.yaml", "farm", ["jarRecipes"]);
        RemoveKeys("items.yaml", "items", farm.JarRecipes.Values.Select(r => r.ProductItem));

        void RemoveKeys(string file, string section, IEnumerable<string> keys)
        {
            var yaml = new YamlStream();
            var path = Path.Combine(directory, file);
            using (var input = File.OpenText(path))
            {
                yaml.Load(input);
            }
            var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
            var entries = (YamlMappingNode)root.Children[section];
            foreach (var key in keys)
            {
                entries.Children.Remove(key);
            }
            using var output = File.CreateText(path);
            yaml.Save(output, assignAnchors: false);
        }
    }

    private static async Task CheckJarAsync(string id, FarmResult state, FarmCropView raw, Clock clock, FailedWrite writes,
        LogicThread logic, PlayerService players, EntityManager entities, ServerConfiguration oldConfig,
        Func<FarmCommand, Task<FarmResult>> send, CancellationToken stop)
    {
        var recipe = state.JarRecipes.Single(r => r.Crop == raw.Id);
        var read = new FarmCommand { Operation = FarmOperation.Read };
        FarmCommand Command(FarmOperation op, string crop = "", int quantity = 0, int plot = 0) => new()
        {
            Operation = op, Crop = crop, Quantity = quantity, Plot = plot,
            ExpectedRevision = state.Revision, RequestId = Guid.NewGuid().ToString("N")
        };
        static void Check(bool ok, string detail)
        {
            if (!ok)
            {
                throw new Exception(detail);
            }
        }

        Check(raw.Id == "river_radish" && raw.ShipPrice == 7 && recipe.ShipPrice == 18 && recipe.Days == 1,
            "示例菜圃须可在生卖河湾萝卜和腌制增值之间选择。");
        await Refused(() => send(Command(FarmOperation.JarCollect)), StatusCode.FailedPrecondition);
        await Refused(() => send(Command(FarmOperation.JarStart, raw.Id, 2)), StatusCode.InvalidArgument);
        var put = Command(FarmOperation.JarStart, raw.Id);
        var readyAt = state.NextDayAt;
        writes.Reject = true;
        await Refused(() => send(put), StatusCode.Unavailable);
        state = await send(put);
        Check(state.Jar is { Ready: false } && state.Jar.ReadyAt == readyAt && state.Jar.ProductName == recipe.ProductName &&
            state.Crops.Single(c => c.Id == raw.Id).Produce == raw.Yield - 1, "投缸未锁定原料、成品和日界。");
        Check((await send(put)).Equals(state), "相同投缸请求重扣了原料或推进了版本。");
        await Refused(() => send(Command(FarmOperation.JarStart, raw.Id)), StatusCode.FailedPrecondition);
        await Refused(() => send(Command(FarmOperation.JarShip, raw.Id, 1)), StatusCode.FailedPrecondition);

        var other = await players.CreateAsync(stop);
        var separate = await logic.InvokeAsync(() => other.ApplyFarmAsync(new ApplyFarmCommand { BaseId = other.Id, Command = read },
            oldConfig, clock, stop), stop);
        Check(separate.Jar is null && separate.JarRecipes.Count == 0, "旧配置下的其他玩家应为无机器的普通菜圃。");

        await entities.DestroyAsync(id, stop);
        var restored = await players.LoadAsync(id, stop);
        Task<FarmResult> WithOldConfig(FarmCommand cmd) => logic.InvokeAsync(() => restored.ApplyFarmAsync(
            new ApplyFarmCommand { BaseId = id, Command = cmd }, oldConfig, clock, stop), stop);
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(readyAt - 1);
        state = await WithOldConfig(read);
        Check(!state.Jar.Ready && state.Jar.ReadyAt == readyAt && state.JarRecipes.Count == 0, "重登或撤配方改变了在制批次。");
        await Refused(() => WithOldConfig(Command(FarmOperation.JarCollect)), StatusCode.FailedPrecondition);
        clock.Now = clock.Now.AddMilliseconds(1);
        Check((await WithOldConfig(read)).Jar.Ready, "原完工毫秒应立即可取。");
        clock.Now = clock.Now.AddDays(3);
        var collect = Command(FarmOperation.JarCollect);
        writes.Reject = true;
        await Refused(() => WithOldConfig(collect), StatusCode.Unavailable);
        state = await WithOldConfig(collect);
        var bag = await logic.InvokeAsync(() => restored.ReadInventoryAsync(id, oldConfig, stop, clock), stop);
        Check(state.Jar is null && bag.Items.Single(i => i.ItemId == recipe.ProductItem).Quantity == 1,
            "跨数日并撤配方后仍须收取原定的一件实物。");

        await entities.DestroyAsync(id, stop);
        await players.LoadAsync(id, stop);
        state = await send(collect);
        Check(state.JarRecipes.Single(r => r.Crop == raw.Id).Stock == 1, "重登后同号收取重复入包。");
        await Refused(() => send(put), StatusCode.Aborted);
        await Refused(() => send(Command(FarmOperation.JarCollect)), StatusCode.FailedPrecondition);
        await Refused(() => send(Command(FarmOperation.JarShip, raw.Id, 2)), StatusCode.FailedPrecondition);
        var ship = Command(FarmOperation.JarShip, raw.Id, 1);
        state = await send(ship);
        var due = state.NextDayAt;
        Check(state.JarRecipes.Single(r => r.Crop == raw.Id).Stock == 0 && state.PendingCoins == recipe.ShipPrice &&
            state.Coins == 0, "成品出货应扣掉实物，按成品单价进入原有待结货款。");
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(due - 1);
        Check((await send(ship)).PendingCoins == recipe.ShipPrice, "出货重试不应提前或重复结款。");
        clock.Now = clock.Now.AddMilliseconds(1);
        state = await send(read);
        Check(state.PendingCoins == 0 && state.Coins == recipe.ShipPrice && (await send(ship)).Coins == state.Coins,
            "次日日界必须只结清一次成品货款。");

        var beans = state.Crops.Single(c => c.Id == "green_bean");
        var beanRecipe = state.JarRecipes.Single(r => r.Crop == beans.Id);
        state = await send(Command(FarmOperation.Plant, beans.Id, plot: 2));
        for (int i = 0; i < beans.GrowthDays; i++)
        {
            state = await send(Command(FarmOperation.Water, plot: 2));
            clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        }
        state = await send(Command(FarmOperation.Harvest, plot: 2));
        state = await send(Command(FarmOperation.JarStart, beans.Id));
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        state = await send(read);
        Check(beanRecipe.Days == 2 && !state.Jar.Ready, "酸豆角不能套用萝卜的一日配方。");
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(state.NextDayAt);
        state = await send(Command(FarmOperation.JarCollect));
        Check(state.JarRecipes.Single(r => r.Crop == beans.Id).Stock == 1 && state.Crops.Single(c => c.Id == beans.Id).Produce == beans.Yield - 1,
            "一缸只消耗一份青荚豆，并在第二个日界产出酸豆角。");
    }
}
