using System.Text.Json.Serialization;

namespace TGame.Client;

internal sealed record FarmPlot(int Number, string Crop, int Growth, bool Watered, bool Ready);
internal sealed record FarmCrop(string Id, string SeedName, string ProduceName, int GrowthDays, int Yield,
    int BuyPrice, int ShipPrice, int StarterSeeds, long Seeds, long Produce);
internal sealed record FarmJarRecipe(string Crop, string ProductItem, string ProductName, int Days, int ShipPrice, long Stock);
internal sealed record FarmJarBatch(string InputName, string ProductName, long ReadyAt, bool Ready);
internal sealed record FarmView(string BaseId, string SceneId, string Version, long Day, long NextDayAt,
    long ServerNow, long Revision, bool StarterClaimed, string CurrencyName, long Coins, long PendingCoins,
    FarmPlot[] Plots, FarmCrop[] Crops, FarmJarRecipe[]? JarRecipes = null, FarmJarBatch? Jar = null,
    bool RainingToday = false, bool RainingTomorrow = false)
{
    public bool HasNextDay => NextDayAt <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(FarmView))]
internal partial class FarmJson : JsonSerializerContext;
