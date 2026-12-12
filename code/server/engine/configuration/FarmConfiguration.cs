using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace TGame;

public sealed record WaterTowerOptions
{
    public string Material { get; init; } = "";
    public int Cost { get; init; }
    public int Radius { get; init; }
}

public sealed record FarmCropOptions
{
    public string SeedItem { get; init; } = "";
    public string ProduceItem { get; init; } = "";
    public int GrowthDays { get; init; }
    public int Yield { get; init; }
    public int BuyPrice { get; init; }
    public int ShipPrice { get; init; }
    public int StarterSeeds { get; init; }
}

public sealed partial record FarmOptions(string Scene, GridCell Point, int PlotCount, int DaySeconds,
    IReadOnlyDictionary<string, FarmCropOptions> Crops)
{
    public int MemberLimit { get; init; }
    public int GuildHallBuilders { get; init; }
    public WaterTowerOptions? WaterTower { get; init; }
    public const int DefaultSeasonDays = 7;
    public int SeasonDays { get; init; } = DefaultSeasonDays;
    public FarmWeatherCycle? Weather { get; init; }
    public long DayMilliseconds => DaySeconds * 1000L;

    /// <summary>将服务器 Unix 毫秒换算为菜圃与世界预报共用的游戏日编号。</summary>
    public long GameDayAt(long serverUnixMs) => serverUnixMs / DayMilliseconds;
    public bool RainsOn(long gameDay) => Weather?.RainsOn(gameDay) == true;
}

public sealed partial class ServerConfiguration
{
    public FarmOptions? Farm { get; }

    private sealed partial class FarmDocument
    {
        public string Scene { get; init; } = "";
        public GridCell? Point { get; init; }
        public int PlotCount { get; init; }
        public int MemberLimit { get; init; } = 1;
        public int GuildHallBuilders { get; init; }
        public WaterTowerOptions? WaterTower { get; init; }
        public int? SeasonDays { get; init; }
        public int DaySeconds { get; init; }
        public string[]? WeatherCycle { get; init; }
        public Dictionary<string, FarmCropOptions>? Crops { get; init; }
    }

    private FarmOptions ParseFarm(FarmDocument? document)
    {
        if (document?.Point is not { } point ||
            string.IsNullOrWhiteSpace(document.Scene) ||
            !Scenes.TryGetValue(document.Scene, out var scene) ||
            scene.Kind != SceneKind.World ||
            MarketCurrency is null)
        {
            throw new InvalidDataException("farm requires a World scene, point and marketCurrency.");
        }
        if (scene.BlockedCells.Contains(point) ||
            Math.Abs((long)point.X) > SceneSpace.HalfExtent ||
            Math.Abs((long)point.Y) > SceneSpace.HalfExtent)
        {
            throw new InvalidDataException("The farm point must be reachable inside its scene.");
        }
        if (document.PlotCount is < 1 or > 16 || document.DaySeconds <= 0 || document.Crops is not { Count: > 0 } crops)
        {
            throw new InvalidDataException("farm requires 1–16 plots, a positive day length and at least one crop.");
        }

        if (document.SeasonDays is <= 0)
        {
            throw new InvalidDataException("farm.seasonDays 必须大于零。");
        }
        if (document.GuildHallBuilders < 0)
        {
            throw new InvalidDataException("farm.guildHallBuilders 不能为负，零表示关闭会馆。");
        }
        if (document.MemberLimit < 1)
        {
            throw new InvalidDataException("farm.memberLimit 必须包含院主。");
        }
        var itemIds = new HashSet<string>(StringComparer.Ordinal) { MarketCurrency };
        var hasStarter = false;
        foreach (var (id, crop) in crops)
        {
            if (string.IsNullOrWhiteSpace(id) ||
                id.Trim() != id ||
                crop is null ||
                string.IsNullOrWhiteSpace(crop.SeedItem) ||
                string.IsNullOrWhiteSpace(crop.ProduceItem) ||
                !Items.ContainsKey(crop.SeedItem) ||
                !Items.ContainsKey(crop.ProduceItem) ||
                !itemIds.Add(crop.SeedItem) ||
                !itemIds.Add(crop.ProduceItem))
            {
                throw new InvalidDataException($"Crop '{id}' requires distinct seed and produce catalog items.");
            }
            if (crop.GrowthDays < 1 ||
                crop.Yield < 1 ||
                crop.BuyPrice < 1 ||
                crop.ShipPrice < 1 ||
                crop.StarterSeeds < 0)
            {
                throw new InvalidDataException($"Invalid growing or trading values for crop '{id}'.");
            }
            hasStarter |= crop.StarterSeeds > 0;
        }
        if (!hasStarter)
        {
            throw new InvalidDataException("At least one crop must supply starter seeds.");
        }

        var meals = ParseMeals(document.Meals, itemIds);
        var recipes = ParseJarRecipes(document, crops, itemIds);
        if (document.WaterTower is { } tower &&
            (tower.Cost < 1 || tower.Radius < 1 || !recipes.Values.Any(recipe => recipe.ProductItem == tower.Material)))
        {
            throw new InvalidDataException("水塔需要公仓加工品、正数造价和灌溉范围。");
        }
        return new FarmOptions(document.Scene, point, document.PlotCount, document.DaySeconds,
            new ReadOnlyDictionary<string, FarmCropOptions>(crops))
        {
            MemberLimit = document.MemberLimit,
            GuildHallBuilders = document.GuildHallBuilders,
            SeasonDays = document.SeasonDays ?? FarmOptions.DefaultSeasonDays,
            JarRecipes = recipes,
            WaterTower = document.WaterTower,
            Furnace = ParseFurnace(document.Furnace),
            Pickaxe = ParsePickaxe(document.Pickaxe),
            Sprinkler = ParseSprinkler(document.Sprinkler, document.PlotCount),
            Coop = ParseCoop(document.Coop, itemIds),
            Meals = meals,
            Fair = ParseFair(document.Fair),
            Guide = ParseGuide(document.Guide, scene, meals),
            Weather = document.WeatherCycle is { } cycle ? new FarmWeatherCycle(cycle) : null
        };
    }
}
