using System.Text.Json;
using System.Text.Json.Nodes;
using TGame.Business;

namespace TGame.Client;

public sealed partial class GameSession
{
    public async Task<GuideGiftResult> GuideAsync(string npc, GuideAction action = GuideAction.Read,
        long day = 0, string item = "")
    {
        var data = new JsonObject
        {
            ["action"] = JsonNamingPolicy.KebabCaseLower.ConvertName(action.ToString()),
            ["target"] = npc, ["version"] = Entry.Version, ["day"] = day, ["item"] = item
        };
        var result = action == GuideAction.Read
            ? await scene!.CallAsync(GateOperation.Guide, data, stop)
            : await WriteAsync(scene!, GateOperation.Guide, data);
        var guide = result.Deserialize(GameJson.Default.GuideGiftResult);
        if (guide?.Owner != Entry.BaseId || guide.Version != Entry.Version)
        {
            throw Wire.Missing("guide");
        }
        // Gate 同时输出 optional 值的默认数值和存在标记，反序列化赋值会把默认数值也标为存在。
        if (result["order"]?["hasNextRainDay"]?.GetValue<bool>() == false)
        {
            guide.Order.ClearNextRainDay();
        }
        return guide;
    }

    public async Task<FairResult> FairAsync(long? history = null, string item = "", long day = 0)
    {
        var data = new JsonObject { ["version"] = Entry.Version };
        JsonObject result;
        if (item.Length == 0)
        {
            data["action"] = "read";
            if (history.HasValue)
            {
                data["history"] = history;
            }
            result = await scene!.CallAsync(GateOperation.HarvestFair, data, stop);
        }
        else
        {
            data["action"] = "show";
            data["item"] = item;
            data["day"] = day;
            result = await WriteAsync(scene!, GateOperation.HarvestFair, data);
        }
        var fair = result.Deserialize(GameJson.Default.FairResult);
        if (fair?.Owner != Entry.BaseId || fair.Version != Entry.Version)
        {
            throw Wire.Missing("harvestFair");
        }
        if (result["hasLastEntry"]?.GetValue<bool>() == false)
        {
            fair.ClearLastEntry();
        }
        return fair;
    }

    public async Task<DockResult> DockAsync(string item = "", int quantity = 0)
    {
        var data = new JsonObject
        {
            ["action"] = item.Length == 0 ? "read" : "give", ["version"] = Entry.Version,
            ["itemId"] = item, ["quantity"] = quantity
        };
        var result = item.Length == 0
            ? await scene!.CallAsync(GateOperation.Dock, data, stop)
            : await WriteAsync(scene!, GateOperation.Dock, data);
        var board = result.Deserialize(GameJson.Default.DockResult);
        if (board?.BaseId != Entry.BaseId ||
            board.SceneId != Entry.SceneId ||
            board.Version != Entry.Version ||
            board.RequestId != (data["requestId"]?.ToString() ?? ""))
        {
            throw Wire.Missing("dock");
        }
        return board;
    }
}
