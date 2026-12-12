using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Inspect() => Run(async () =>
    {
        await ReadYardAsync();
        YardTools();
    });

    private void YardTools()
    {
        var entry = game.Entry;
        var cell = new Admission.MapPoint(map.Target.X, map.Target.Y);
        if (entry.GatePoint == cell)
        {
            OpenSheet("院门");
            Choice("回到河湾", Leave);
            return;
        }
        for (int i = 0; i < entry.YardPlots.Count; i++)
        {
            if (entry.YardPlots[i] == cell)
            {
                Plot(i + 1);
                return;
            }
        }

        var yard = game.Yard!;
        OpenSheet($"院子工具   ({cell.X}, {cell.Y})");
        Line(yard.Calendar);
        if (entry.YardExtent is { } limit && (Math.Abs(cell.X) > limit.X || Math.Abs(cell.Y) > limit.Y))
        {
            Line("这里已在围栏外。");
            return;
        }
        var target = yard.Tiles.FirstOrDefault(t => t.X == cell.X && t.Y == cell.Y);
        Watch(YardReadMilliseconds, async () =>
        {
            var watch = refreshSheet;
            await game.LandAsync();
            if (busy || watch != refreshSheet)
            {
                return;
            }
            var next = game.Yard!;
            if (next.Revision != yard.Revision ||
                next.Day != yard.Day ||
                next.CanWork != yard.CanWork ||
                target?.Jar?.ReadyAt > yard.Now)
            {
                YardTools();
            }
        });
        if (!yard.CanWork)
        {
            Line("请院主授权共耕后再操作。个人田可帮忙浇水。");
            return;
        }

        if (target == null)
        {
            LandButton("开垦", LandAction.Till);
            LandButton("铺路", LandAction.Pave);
            if (yard.Recipes.Count > 0)
            {
                LandButton("放置腌菜缸", LandAction.PlaceJar);
            }
            if (yard.Tower is { } tower)
            {
                var material = yard.Recipes.Single(r => r.ProductItem == tower.Material);
                Line($"水塔灌溉周围 {tower.Radius} 格，需 {material.ProductName} × {tower.Cost}");
                if (material.Stock >= tower.Cost)
                {
                    LandButton("建水塔", LandAction.BuildTower);
                }
            }
        }
        else if (target.Crop.Length > 0)
        {
            var crop = yard.Crops.Single(c => c.Crop == target.Crop);
            Line($"{crop.Name}    生长 {target.Growth}/{crop.Days} 天");
            if (target.Growth >= crop.Days)
            {
                LandButton("收获到公仓", LandAction.Harvest);
            }
            else if (target.Watered)
            {
                Line("已浇水，等待换日。");
            }
            else
            {
                LandButton("浇水", LandAction.Water);
            }
        }
        else if (target.Jar is { } jar)
        {
            if (jar.ReadyAt <= yard.Now)
            {
                LandButton("成品入仓", LandAction.CollectJar);
            }
            else
            {
                Line($"腌制中，还需约 {(jar.ReadyAt - yard.Now + 999) / 1000} 秒。");
            }
        }
        else
        {
            if (target.Ground == Ground.Soil)
            {
                foreach (var crop in yard.Crops.Where(c => c.Seeds > 0))
                {
                    LandButton($"播种 · {crop.Name}", LandAction.Plant, crop.Crop);
                }
            }
            if (target.Ground == Ground.Jar)
            {
                foreach (var recipe in yard.Recipes)
                {
                    if (yard.Crops.Any(c => c.Crop == recipe.Crop && c.Produce > 0))
                    {
                        LandButton($"腌制 · {recipe.ProductName}", LandAction.StartJar, recipe.Crop);
                    }
                }
            }
            if (!entry.IsYardGuest)
            {
                string clear = target.Ground == Ground.Tower ? "拆水塔（材料不返还）" : "清理地块";
                LandButton(clear, LandAction.Clear);
            }
        }

        Choice("公仓与共耕", Storehouse);
        Choice("刷新地块", Inspect);
        Line("关闭面板，用 Shift + 方向键转身。");
    }

    private void LandButton(string title, LandAction action, string crop = "") =>
        Choice(title, () => Run(async () =>
        {
            await game.LandAsync(action, map.Target.X, map.Target.Y, crop);
            Notice($"{title}    已完成");
            YardTools();
        }));

    private void Storehouse()
    {
        var yard = game.Yard!;
        OpenSheet("小院公仓");
        foreach (var crop in yard.Crops)
        {
            Line($"{crop.Name}    种子 {crop.Seeds}    收成 {crop.Produce}");
        }
        foreach (var product in yard.Recipes)
        {
            Line($"{product.ProductName}  × {product.Stock}");
        }
        if (IsDemo)
        {
            Line("共耕授权需要连接已配置数据库的 Gate。");
        }
        else if (!game.Entry.IsYardGuest)
        {
            Line($"共耕    {yard.Helpers.Count + 1}/{yard.Capacity}");
            foreach (var id in yard.Helpers)
            {
                Choice($"移除 {id}", () => Member(LandAction.RemoveMember, id));
            }
            if (yard.Helpers.Count + 1 < yard.Capacity)
            {
                var friend = new LineEdit { PlaceholderText = "好友角色编号" };
                content.AddChild(friend);
                Choice("授权共耕", () => Member(LandAction.AddMember, friend.Text.Trim()));
            }
        }
        Choice("回到地块", YardTools);
    }

    private void Member(LandAction action, string id) => Run(async () =>
    {
        await game.LandAsync(action, member: id);
        Storehouse();
    });
}
