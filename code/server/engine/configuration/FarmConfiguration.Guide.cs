using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TGame;

public sealed record GuideGiftOptions
{
    public string Npc { get; init; } = "";
    public VillageOrderOptions? Orders { get; init; }
    public int Threshold { get; init; }
    public Dictionary<string, int> Gifts { get; init; } = new();
    public string Recipe { get; init; } = "";
    public string Story { get; init; } = "";
}

public sealed partial record FarmOptions
{
    public GuideGiftOptions? Guide { get; init; }
}

public sealed partial class ServerConfiguration
{
    private sealed partial class FarmDocument
    {
        public GuideGiftOptions? Guide { get; init; }
    }

    private GuideGiftOptions? ParseGuide(GuideGiftOptions? guide, SceneDefinition scene, IReadOnlyDictionary<string, MealRecipe> meals)
    {
        if (guide is null)
        {
            return null;
        }
        if (guide.Threshold <= 0 ||
            string.IsNullOrWhiteSpace(guide.Story) ||
            !scene.Spawns.Any(s => s.Kind == SpawnKind.Npc && s.Key == guide.Npc) ||
            guide.Gifts is not { Count: > 0 } ||
            guide.Gifts.Any(g => g.Value <= 0 || !Items.ContainsKey(g.Key)) ||
            string.IsNullOrWhiteSpace(guide.Recipe) ||
            !meals.TryGetValue(guide.Recipe, out var recipe) ||
            recipe.UnlockKey.Length == 0)
        {
            throw new InvalidDataException("farm.guide requires a local NPC, gift preferences and a locked recipe.");
        }
        ValidateVillageOrders(guide.Orders, meals);
        return guide;
    }
}
