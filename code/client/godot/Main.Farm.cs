using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Meals() => Run(async () =>
    {
        await game.FarmAsync(FarmOperation.ReadMeals);
        OpenSheet("矿洞口粮");
        var combat = game.View.Combat!;
        Line($"生命    {combat.Hp}/{combat.MaxHp}");
        if (game.Farm is not FarmView { Meals.Length: > 0 } farm)
        {
            Line("没有口粮，可回到农舍烹饪。");
            return;
        }
        foreach (var meal in farm.Meals)
        {
            Line($"{meal.Name} × {meal.Stock}    恢复 {meal.Healing} 点生命");
            if (meal.Stock > 0 && !combat.Down && combat.Hp < combat.MaxHp)
            {
                Choice($"吃一份{meal.Name}", () => Run(async () =>
                {
                    await game.FarmAsync(FarmOperation.Eat, crop: meal.Recipe);
                    await game.StepAsync(0, 0);
                    CloseSheet();
                    Notice($"已食用{meal.Name}。");
                }));
            }
        }
        Choice("刷新口粮", Meals);
    });

    private void RestartChallenge() => Run(async () =>
    {
        await game.TravelAsync();
        try
        {
            await game.TravelAsync();
        }
        finally
        {
            if (game.Playing && !lifetime.IsCancellationRequested)
            {
                await EnterAsync();
            }
        }
    });

    private void Farm() => Run(async () =>
    {
        if (!game.Entry.IsYard && !game.Near(game.Entry.FarmPoint))
        {
            Notice("走到农舍附近再打开菜圃。");
            return;
        }
        await game.FarmAsync();
        Garden();
    });

    private void Garden()
    {
        var land = game.Farm!;
        OpenSheet(game.Entry.IsYardGuest ? "好友的菜圃" : "我的菜圃");
        Line($"{land.Calendar}    今天{Weather(land.RainingToday)}    明天{Weather(land.RainingTomorrow)}");

        WatchFarm(Garden);
        if (land is FarmView { StarterClaimed: false })
        {
            FarmButton("领取初始种子", FarmOperation.Claim);
        }
        if (game.InWorld)
        {
            Choice("进入小院", () => Travel(yard: true));
            Choice("农舍商店与工坊", Workshop);
            Choice("丰收集市", () => Fair());
        }
        foreach (var plot in land.Plots)
        {
            int number = plot.Number;
            var crop = land.ProduceName(plot.Crop) ?? "空地";
            var state = plot.Watered ? "湿润" : "干燥";
            if (plot.Ready)
            {
                state = "成熟";
            }
            Choice($"{number} 号田     {crop}     {state}", () => Plot(number));
        }
        if (game.Entry.IsYard)
        {
            Line("院内操作需要靠近田地。按住 Shift 再按方向键可以原地转身。");
        }
        Choice("刷新田况", Farm);
    }

    private static string Weather(bool rain) => rain ? "雨" : "晴";

    private void Plot(int number)
    {
        var land = game.Farm!;
        var plot = land.Plots.Single(p => p.Number == number);
        OpenSheet($"{number} 号田");
        Line(land.Calendar);
        WatchFarm(() => Plot(number));
        if (plot.Sprinkled)
        {
            Line("喷头覆盖");
        }
        if (game.Entry.IsYard && !game.Near(game.Entry.YardPlots[number - 1]))
        {
            Line("请走近这块田再操作。");
        }
        else if (plot.Crop.Length == 0 && land is FarmView farm)
        {
            if (!farm.StarterClaimed)
            {
                FarmButton("领取初始种子", FarmOperation.Claim);
            }
            foreach (var crop in farm.Crops)
            {
                Line($"{crop.SeedName}  × {crop.Seeds}    生长 {crop.GrowthDays} 天");
                if (crop.Seeds > 0)
                {
                    FarmButton($"播种 · {crop.ProduceName}", FarmOperation.Plant, number, crop.Id);
                }
            }
        }
        else if (plot.Crop.Length > 0)
        {
            Line($"{land.ProduceName(plot.Crop)}    已生长 {plot.Growth} 天");
            if (plot.Ready && !game.Entry.IsYardGuest)
            {
                FarmButton("收获到背包", FarmOperation.Harvest, number);
            }
            else if (!plot.Watered && !plot.Ready)
            {
                FarmButton("浇水", FarmOperation.Water, number);
            }
            else
            {
                Line(plot.Ready ? "已成熟" : "已浇水，等待换日。");
            }
        }
        Choice("查看全部田地", Garden);
    }

    private void WatchFarm(Action redraw)
    {
        var land = game.Farm!;
        var timers = new List<(string Label, long At)>();
        if (land.HasNextDay)
        {
            timers.Add(("换日", land.NextDayAt));
        }
        if (land is FarmView farm)
        {
            if (farm.Furnace is { Ready: false, ReadyAt: > 0 } furnace)
            {
                timers.Add(("冶炼", furnace.ReadyAt));
            }
            if (farm.Jar is { Ready: false } jar)
            {
                timers.Add(("腌制", jar.ReadyAt));
            }
        }
        if (timers.Count == 0)
        {
            return;
        }
        var countdown = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        void Tick()
        {
            var now = game.FarmNow;
            countdown.Text = string.Join("    ", timers.Select(t => $"{t.Label} {Math.Max(0, t.At - now + 999) / 1000} 秒"));
        }
        content.AddChild(countdown);
        Tick();
        Watch(1000, async () =>
        {
            var watch = refreshSheet;
            if (timers.All(t => t.At > game.FarmNow) && !game.Entry.IsYard)
            {
                Tick();
                return;
            }
            await game.FarmAsync();
            if (!busy && watch == refreshSheet)
            {
                if (game.Farm!.Day != land.Day || game.Farm.Revision != land.Revision || timers.Any(t => t.At <= game.FarmNow))
                {
                    redraw();
                }
                else
                {
                    Tick();
                }
            }
        });
    }

    private void FarmButton(string title, FarmOperation operation, int number = 0, string crop = "", SpinBox? amount = null) =>
        Choice(title, () => Run(async () =>
        {
            await game.FarmAsync(operation, number, crop, (int)(amount?.Value ?? 1));
            Notice($"{title}    已完成");
            if (number > 0)
            {
                Plot(number);
            }
            else if (operation == FarmOperation.Claim)
            {
                Garden();
            }
            else
            {
                Workshop();
            }
        }));

    private void Workshop()
    {
        var farm = (FarmView)game.Farm!;
        OpenSheet("商店与工坊");
        Line($"{farm.CurrencyName}  {farm.Coins}     待结算  {farm.PendingCoins}");
        Choice("回到菜圃", Garden);
        WatchFarm(Workshop);
        var quantity = Amount("买种与出货数量    ·    按单价结算");
        foreach (var crop in farm.Crops)
        {
            Line($"{crop.ProduceName}  × {crop.Produce}     种子  × {crop.Seeds}");
            if (farm.Coins >= crop.BuyPrice)
            {
                FarmButton($"买种 · {crop.SeedName}  {crop.BuyPrice}", FarmOperation.Buy, crop: crop.Id, amount: quantity);
            }
            if (crop.Produce > 0)
            {
                FarmButton($"出货 · {crop.ProduceName}  {crop.ShipPrice}", FarmOperation.Ship, crop: crop.Id, amount: quantity);
            }
        }

        if (farm.Jar is { } jar)
        {
            Line($"腌菜缸    {jar.ProductName}");
            if (jar.Ready)
            {
                FarmButton("收取成品", FarmOperation.JarCollect);
            }
        }
        foreach (var recipe in farm.JarRecipes ?? [])
        {
            var raw = farm.Crops.Single(c => c.Id == recipe.Crop);
            if (farm.Jar == null && raw.Produce > 0)
            {
                FarmButton($"腌制 · {recipe.ProductName}", FarmOperation.JarStart, crop: raw.Id);
            }
            if (recipe.Stock > 0)
            {
                FarmButton($"出货 · {recipe.ProductName}  {recipe.ShipPrice}", FarmOperation.JarShip, crop: raw.Id, amount: quantity);
            }
        }
        if (farm.Furnace is { } furnace)
        {
            Line($"{furnace.OreName}  {furnace.Ore}    {furnace.BarName}  {furnace.Bars}");
            if (furnace.Ready)
            {
                FarmButton("收取铜锭", FarmOperation.CollectBar);
            }
            else if (furnace.ReadyAt == 0 && furnace.Ore >= furnace.OreCost)
            {
                FarmButton($"冶炼 · 铜矿 × {furnace.OreCost}", FarmOperation.LightFurnace);
            }
        }
        if (farm.Pickaxe is { Owned: false } pick && pick.Bars >= pick.Cost)
        {
            FarmButton($"打造铜镐 · 铜锭 × {pick.Cost}", FarmOperation.ForgePickaxe);
        }
        if (farm.Sprinkler is { Installed: false } kit && kit.Bars >= kit.Cost)
        {
            FarmButton($"安装喷头 · 铜锭 × {kit.Cost}", FarmOperation.InstallSprinkler);
        }
        if (farm.Sprinkler is { Installed: true } sprinkler)
        {
            var status = sprinkler.Active ? "自动灌溉中" : "下次换日生效";
            Line($"喷头    {status}    覆盖 {string.Join("、", sprinkler.Plots)} 号田");
        }
        if (farm.Coop is { } coop)
        {
            if (!coop.Built)
            {
                FarmButton($"建鸡舍 · 木材 {coop.WoodCost}  金币 {coop.CoinCost}", FarmOperation.BuildCoop);
            }
            else
            {
                Line($"{coop.Status}\n饲料 {coop.Feed}    鸡蛋 {coop.Eggs}");
                if (coop.Ready)
                {
                    FarmButton("收鸡蛋", FarmOperation.CollectEgg);
                }
                else if (coop.ReadyAt == 0 && coop.Feed > 0)
                {
                    FarmButton("喂鸡", FarmOperation.FeedChicken);
                }
            }
        }
        foreach (var meal in farm.Meals ?? [])
        {
            var state = meal.Unlocked ? $"恢复 {meal.Healing} 生命" : "食谱尚未解锁";
            Line($"{meal.Name} × {meal.Stock}    {state}");
            Line(string.Join("    ", meal.Ingredients.Select(row => $"{row.Name} {row.Stock}/{row.Quantity}")));
            if (meal.CanCook)
            {
                FarmButton($"烹饪 · {meal.Name}", FarmOperation.Cook, crop: meal.Recipe);
            }
        }
    }
}
