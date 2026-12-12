using System.Text.Json.Serialization;

namespace TGame.Client;

internal sealed record FarmPlot(int Number, string Crop, int Growth, bool Watered, bool Ready, bool Sprinkled = false);
internal sealed record FarmCrop(string Id, string SeedName, string ProduceName, int GrowthDays, int Yield,
    int BuyPrice, int ShipPrice, int StarterSeeds, long Seeds, long Produce);
internal sealed record FarmJarRecipe(string Crop, string ProductItem, string ProductName, int Days, int ShipPrice, long Stock);
internal sealed record FarmJarBatch(string InputName, string ProductName, long ReadyAt, bool Ready);
internal sealed record MealIngredient(string Name, int Quantity, long Stock);
internal sealed record MealView(string Recipe, string Name, int Healing, long Stock, bool Unlocked, bool CanCook, MealIngredient[] Ingredients);
internal sealed record FarmSprinkler(string BarName, int Cost, long Bars, int[] Plots, bool Installed, bool Active, long StartsAt);
internal sealed record FarmPickaxe(string BarName, int Cost, long Bars, bool Owned);
internal sealed record FarmFurnace(string OreName, string BarName, int OreCost, int Days, long Ore, long Bars, long ReadyAt, bool Ready)
{
    public string State => this switch { { Ready: true } => "ready", { ReadyAt: > 0 } => "burning", _ => "empty" };
}
internal sealed record ChickenCoop(bool Built, long ReadyAt, bool Ready, int WoodCost, int CoinCost, long Wood, long Feed, long Eggs)
{
    public string Status => this switch { { Ready: true } => "鸡蛋可收取", { ReadyAt: > 0 } => "已喂养，换日后产蛋", _ => "母鸡等待喂养" };
}
internal abstract record FarmLand(string BaseId, string SceneId, string Version, long Day, long NextDayAt,
    long ServerNow, long Revision, FarmPlot[] Plots, bool RainingToday, bool RainingTomorrow)
{
    public string Calendar { get; init; } = "";
    public bool HasNextDay => NextDayAt <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
    public abstract string? ProduceName(string id);
}

internal sealed record YardCrop(string Id, string ProduceName);
internal sealed record GuestFarmView(string BaseId, string SceneId, string Version, long Day, long NextDayAt,
    long ServerNow, long Revision, FarmPlot[] Plots, bool RainingToday = false, bool RainingTomorrow = false,
    YardCrop[]? Crops = null)
    : FarmLand(BaseId, SceneId, Version, Day, NextDayAt, ServerNow, Revision, Plots, RainingToday, RainingTomorrow)
{
    public override string? ProduceName(string id) => Crops?.FirstOrDefault(c => c.Id == id)?.ProduceName;
}

internal sealed record FarmView(string BaseId, string SceneId, string Version, long Day, long NextDayAt,
    long ServerNow, long Revision, bool StarterClaimed, string CurrencyName, long Coins, long PendingCoins,
    FarmPlot[] Plots, FarmCrop[] Crops, FarmJarRecipe[]? JarRecipes = null, FarmJarBatch? Jar = null,
    bool RainingToday = false, bool RainingTomorrow = false, FarmFurnace? Furnace = null, FarmSprinkler? Sprinkler = null,
    ChickenCoop? Coop = null, MealView[]? Meals = null, FarmPickaxe? Pickaxe = null)
    : FarmLand(BaseId, SceneId, Version, Day, NextDayAt, ServerNow, Revision, Plots, RainingToday, RainingTomorrow)
{
    public override string? ProduceName(string id) => Crops.FirstOrDefault(c => c.Id == id)?.ProduceName;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(FarmView))]
[JsonSerializable(typeof(GuestFarmView))]
internal partial class FarmJson : JsonSerializerContext;
