using System.Text.Json;
using TGame.Business;

namespace TGame.Client;

public sealed partial class GameSession
{
    private ItemCatalog? catalog;
    public BridgeChapter? Chapter { get; private set; }

    public async Task<PlayerInventoryView> InventoryAsync()
    {
        var data = await main.CallAsync(GateOperation.Inventory, new(), stop);
        var bag = data.Deserialize(GameJson.Default.PlayerInventoryView);
        if (bag?.Inventory?.BaseId != Entry.BaseId || bag.Catalog == null)
        {
            throw Wire.Missing("inventory");
        }
        catalog = bag.Catalog;
        return bag;
    }

    public async Task<WorldOutlineView> WorldBlocksAsync()
    {
        var data = await scene!.CallAsync(GateOperation.WorldBlocks, new(), stop);
        return WorldOutlineView.Read(data, Entry);
    }

    public async Task<QuestSnapshot> QuestsAsync()
    {
        var data = await main.CallAsync(GateOperation.Quests, new(), stop);
        var log = data.Deserialize(GameJson.Default.QuestSnapshot);
        if (log?.BaseId != Entry.BaseId)
        {
            throw Wire.Missing("baseId");
        }
        Chapter = log.Chapter;
        return log;
    }

    public bool IsGuide(SceneEntity actor) =>
        InWorld && Entry.Name == Chapter?.World && actor.SpawnKey == Chapter.GuideSpawn;

    public bool IsObjective(SceneEntity actor) => Chapter?.Target switch
    {
        "guide" or "return" => IsGuide(actor),
        "fish" => InWorld && Entry.Name == Chapter.World && actor.SpawnKey == Chapter.FishSpawn,
        "boss" => !InWorld && actor.WaveTarget,
        _ => false
    };

    public async Task<StoryFrame?> StoryAsync(StoryFrame? current = null, bool skip = false)
    {
        var data = current == null
            ? await scene!.CallAsync(GateOperation.Story, new(), stop)
            : await scene!.CallAsync(GateOperation.StoryChoice, new()
            {
                ["version"] = Entry.Version, ["storyId"] = current.StoryId,
                ["cursor"] = current.Cursor, ["skip"] = skip
            }, stop);
        var frame = data.Deserialize(GameJson.Default.StoryFrame) ?? throw Wire.Missing("storyId");
        return frame.StoryId.Length == 0 ? null : frame;
    }
}
