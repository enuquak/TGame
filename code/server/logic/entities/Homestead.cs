using Grpc.Core;
using TGame.Business;
using TGame.Business.Properties;
using static TGame.Server.Logic.AccountDirectory;

namespace TGame.Server.Logic;

internal sealed partial class Homestead(string owner, ServerConfiguration config, HomesteadState state)
{
    private FarmOptions Farm => config.Farm!;
    private long nowMs;
    private long Day => Farm.GameDayAt(nowMs);

    internal static HomesteadState Create(FarmOptions options)
    {
        var farm = new HomesteadState();
        foreach (var crop in options.Crops.Values)
        {
            farm.Stock[crop.SeedItem] = crop.StarterSeeds;
        }
        return farm;
    }

    internal void Advance(DateTimeOffset now)
    {
        nowMs = now.ToUnixTimeMilliseconds();
        var day = Day;
        foreach (var tile in state.Tiles)
        {
            if (tile.Crop.Length == 0 || day <= tile.Day)
            {
                continue;
            }

            // 建拆水塔前会先结算旧布局，当前布局只影响之后的日界。
            long wet = day - tile.Day;
            if (!Irrigated(tile))
            {
                wet = Farm.Weather?.CountRain(tile.Day, day) ?? 0;
                if (tile.Watered && !Farm.RainsOn(tile.Day))
                {
                    wet++;
                }
            }
            tile.Growth = (int)Math.Min(Farm.Crops[tile.Crop].GrowthDays, tile.Growth + wet);
            tile.Day = day;
            tile.Watered = false;
        }
    }

    private bool Irrigated(LandTile tile) => Farm.WaterTower is { } tower &&
        state.Tiles.Any(t => t.Ground == Ground.Tower && Math.Abs(t.X - tile.X) + Math.Abs(t.Y - tile.Y) <= tower.Radius);

    private bool CanWork(string actor) => actor == owner || state.Helpers.Contains(actor);

    internal LandView View(long revision, string actor)
    {
        var day = Day;
        var view = new LandView
        {
            Owner = owner, Revision = revision, Day = day, Now = nowMs, Calendar = Farm.DateLabel(day)
        };
        foreach (var tile in state.Tiles)
        {
            var display = tile.Clone();
            display.Watered |= tile.Crop.Length > 0 && (Farm.RainsOn(day) || Irrigated(tile));
            view.Tiles.Add(display);
        }
        view.CanWork = CanWork(actor);
        if (!view.CanWork)
        {
            return view;
        }
        if (actor == owner)
        {
            view.Helpers.Add(state.Helpers);
            view.Capacity = Farm.MemberLimit;
            if (Farm.WaterTower is { } tower)
            {
                view.Tower = new TowerPlan { Material = tower.Material, Cost = tower.Cost, Radius = tower.Radius };
            }
        }
        foreach (var (key, crop) in Farm.Crops)
        {
            view.Crops.Add(new FarmStock
            {
                Crop = key, Name = config.Items[crop.ProduceItem], Days = crop.GrowthDays,
                Seeds = Balance(crop.SeedItem), Produce = Balance(crop.ProduceItem)
            });
        }
        foreach (var (key, recipe) in Farm.JarRecipes)
        {
            view.Recipes.Add(new FarmJarRecipeView
            {
                Crop = key, ProductItem = recipe.ProductItem, ProductName = config.Items[recipe.ProductItem],
                Days = recipe.Days, ShipPrice = recipe.ShipPrice, Stock = Balance(recipe.ProductItem)
            });
        }
        return view;
    }

    private long Balance(string item) => state.Stock.GetValueOrDefault(item);

    internal bool Apply(ChangeLand request, long revision)
    {
        var cmd = request.Command ?? throw Error(StatusCode.InvalidArgument, "缺少土地指令。");
        if (cmd.Action == LandAction.Inspect)
        {
            return false;
        }
        if (!CanWork(request.Actor) ||
            (request.Actor != owner && cmd.Action is LandAction.AddMember or LandAction.RemoveMember or LandAction.Clear or LandAction.BuildTower))
        {
            throw Error(StatusCode.PermissionDenied, "没有此项共耕权限。");
        }
        if (string.IsNullOrWhiteSpace(cmd.RequestId) || cmd.RequestId.Length > 128)
        {
            throw Error(StatusCode.InvalidArgument, "需要有效的请求号。");
        }
        if (state.Last?.Actor == request.Actor && state.Last.Command.RequestId == cmd.RequestId)
        {
            if (!state.Last.Equals(request))
            {
                throw Error(StatusCode.AlreadyExists, "请求号已经用于其他操作。");
            }
            return false;
        }
        if (cmd.Revision != revision)
        {
            throw Error(StatusCode.Aborted, "土地已变化，请刷新。");
        }

        if (cmd.Action is LandAction.AddMember or LandAction.RemoveMember)
        {
            ChangeMember(cmd);
        }
        else if (cmd.Action is LandAction.Plant or LandAction.Water or LandAction.Harvest)
        {
            Grow(cmd);
        }
        else if (cmd.Action is LandAction.StartJar or LandAction.CollectJar)
        {
            UseJar(cmd);
        }
        else
        {
            ChangeTile(cmd);
        }
        state.Last = request;
        return true;
    }

    private void ChangeMember(LandCommand cmd)
    {
        if (!IdText.IsValid(cmd.Member) || cmd.Member == owner)
        {
            throw Error(StatusCode.InvalidArgument, "请选择一位好友。");
        }
        if (cmd.Action == LandAction.RemoveMember)
        {
            state.Helpers.Remove(cmd.Member);
            return;
        }
        if (!state.Helpers.Contains(cmd.Member))
        {
            if (state.Helpers.Count + 1 >= Farm.MemberLimit)
            {
                throw Error(StatusCode.ResourceExhausted, "共耕成员已满。");
            }
            state.Helpers.Add(cmd.Member);
        }
    }

    private void Grow(LandCommand cmd)
    {
        var day = Day;
        var tile = state.Tiles.SingleOrDefault(t => t.X == cmd.X && t.Y == cmd.Y);
        if (tile?.Ground != Ground.Soil)
        {
            throw Error(StatusCode.FailedPrecondition, "请先开垦耕地。");
        }
        if (cmd.Action == LandAction.Plant)
        {
            if (tile.Crop.Length != 0 || !Farm.Crops.TryGetValue(cmd.Crop, out var seed) || Balance(seed.SeedItem) == 0)
            {
                throw Error(StatusCode.FailedPrecondition, "播种需要空田和公仓种子。");
            }
            state.Stock[seed.SeedItem]--;
            tile.Crop = cmd.Crop;
            tile.Day = day;
            return;
        }
        if (!Farm.Crops.TryGetValue(tile.Crop, out var crop))
        {
            throw Error(StatusCode.FailedPrecondition, "地块没有作物。");
        }
        if (cmd.Action == LandAction.Water)
        {
            if (tile.Watered ||
                Farm.RainsOn(day) ||
                Irrigated(tile) ||
                tile.Growth >= crop.GrowthDays)
            {
                throw Error(StatusCode.FailedPrecondition, "今天无需浇水。");
            }
            tile.Watered = true;
            return;
        }
        if (tile.Growth < crop.GrowthDays)
        {
            throw Error(StatusCode.FailedPrecondition, "作物未成熟。");
        }

        // 共耕地收获后留一颗种，不动任何成员的私人背包。
        state.Stock[crop.ProduceItem] = checked(Balance(crop.ProduceItem) + crop.Yield);
        state.Stock[crop.SeedItem]++;
        tile.Crop = "";
        tile.Growth = 0;
        tile.Watered = false;
    }

    private void UseJar(LandCommand cmd)
    {
        var tile = state.Tiles.SingleOrDefault(t => t.X == cmd.X && t.Y == cmd.Y);
        if (tile?.Ground != Ground.Jar)
        {
            throw Error(StatusCode.FailedPrecondition, "请先放置腌菜缸。");
        }
        if (cmd.Action == LandAction.CollectJar)
        {
            if (tile.Jar is not { } batch || nowMs < batch.ReadyAt)
            {
                throw Error(StatusCode.FailedPrecondition, "没有可收取的成品。");
            }
            state.Stock[batch.ProductItem] = checked(Balance(batch.ProductItem) + 1);
            tile.Jar = null;
            return;
        }
        if (tile.Jar != null || !Farm.JarRecipes.TryGetValue(cmd.Crop, out var recipe))
        {
            throw Error(StatusCode.FailedPrecondition, "投料需要空缸和对应配方。");
        }
        var input = Farm.Crops[cmd.Crop].ProduceItem;
        if (Balance(input) == 0)
        {
            throw Error(StatusCode.FailedPrecondition, "公仓里没有这种收成。");
        }
        state.Stock[input]--;
        tile.Jar = new SavedFarmJar
        {
            InputItem = input, ProductItem = recipe.ProductItem,
            ReadyAt = FarmProduction.ReadyAt(Farm, nowMs, recipe.Days)
        };
    }

    private void ChangeTile(LandCommand command)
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

        var previous = state.Tiles.SingleOrDefault(tile => tile.X == cell.X && tile.Y == cell.Y);
        if (command.Action == LandAction.Clear && previous is { Crop.Length: 0, Jar: null })
        {
            state.Tiles.Remove(previous);
            return;
        }
        if (previous != null)
        {
            throw Error(StatusCode.FailedPrecondition, "此格已经被占用。");
        }
        var ground = command.Action switch
        {
            LandAction.Till => Ground.Soil,
            LandAction.Pave => Ground.Path,
            LandAction.PlaceJar when Farm.JarRecipes.Count > 0 => Ground.Jar,
            LandAction.BuildTower when Farm.WaterTower != null => Ground.Tower,
            _ => throw Error(StatusCode.FailedPrecondition, "请选择可用的改造方式。")
        };
        if (ground == Ground.Tower)
        {
            var tower = Farm.WaterTower!;
            if (Balance(tower.Material) < tower.Cost)
            {
                throw Error(StatusCode.FailedPrecondition, "公仓建造材料不足。");
            }
            state.Stock[tower.Material] -= tower.Cost;
        }
        state.Tiles.Add(new LandTile { X = cell.X, Y = cell.Y, Ground = ground });
    }
}
