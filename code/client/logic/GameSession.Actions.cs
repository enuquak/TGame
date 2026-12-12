using System.Text.Json.Nodes;
using TGame.Business;
using TGame.Client.Engine;

namespace TGame.Client;

// Gate 的实体类型包括运行期生成的通道，和配置里的出生点种类并不一一对应。
public static class ActorKind
{
    public const string Player = "player";
    public const string Npc = "npc";
    public const string Monster = "monster";
    public const string Tree = "tree";
    public const string Grass = "grass";
    public const string Fish = "fish";
    public const string Fishing = "fishing";
    public const string Ore = "ore";
    public const string Rockfall = "rockfall";
    public const string Descent = "mine-descent";
    public const string Ladder = "mine-ladder";
}

public sealed partial class GameSession
{
    private readonly Dictionary<string, string> pending = [];

    public bool Near(Admission.MapPoint? point) =>
        point != null && DistanceSquared(point.X, point.Y) <= Entry.InteractionRadius * Entry.InteractionRadius;

    public double DistanceSquared(double x, double y)
    {
        var dx = View.Self.X - x;
        var dy = View.Self.Y - y;
        return dx * dx + dy * dy;
    }

    public async Task<string> InventoryAsync()
    {
        var data = await main.CallAsync(GateOperation.Inventory, new(), stop);
        var inventory = data["inventory"];
        if (Wire.Text(inventory, "baseId") != Entry.BaseId)
        {
            throw Wire.Missing("baseId");
        }
        var names = data["catalog"]?["names"]?.AsObject() ?? throw Wire.Missing("names");
        var items = inventory!["items"]?.AsArray() ?? throw Wire.Missing("items");
        var lines = new List<string>();
        foreach (var item in items)
        {
            var id = Wire.Text(item, "itemId");
            lines.Add($"{names[id] ?? id}  ×  {item!["quantity"]}");
        }
        return lines.Count == 0 ? "背包还是空的" : string.Join('\n', lines);
    }

    public async Task<string> InteractAsync(SceneEntity target)
    {
        var line = View.Fishing;
        bool fishing = target.Kind == ActorKind.Fishing;
        bool reel = fishing && line is { CanReel: true } && line.TargetId == target.Id;
        if (!pending.TryGetValue(target.Id, out var id))
        {
            id = reel ? line!.RequestId : RequestId();
            pending.Add(target.Id, id);
        }

        var command = new JsonObject
        {
            ["version"] = Entry.Version, ["targetId"] = target.Id, ["requestId"] = id
        };
        if (fishing)
        {
            command["fishing"] = (reel ? FishingAction.Reel : FishingAction.Cast).ToString();
        }

        var op = target.Kind == ActorKind.Monster ? GateOperation.Attack : GateOperation.Interact;
        JsonObject reply;
        try
        {
            reply = await scene!.CallAsync(op, command, stop);
        }
        catch (GateRejectedException error) when (error.Message is "ResourceExhausted" or "AlreadyExists" or "InvalidArgument" or "FailedPrecondition")
        {
            pending.Remove(target.Id);
            throw;
        }

        if (Wire.Text(reply, "version") != Entry.Version ||
            Wire.Text(reply, "targetId") != target.Id ||
            Wire.Text(reply, "requestId") != id)
        {
            throw new InvalidDataException("场景动作回执不匹配。");
        }
        if (reply["pending"]?.GetValue<bool>() == true)
        {
            return "正在结算，重复操作可确认结果。";
        }
        pending.Remove(target.Id);

        if (op == GateOperation.Attack)
        {
            return Wire.Text(reply, "reason") switch
            {
                "killed" or "dead" => $"{target.Name} 已倒下",
                "hit" => $"{target.Name}  ·  剩余生命 {reply["hp"]}/{reply["maxHp"]}",
                "cooldown" => "稍等片刻再攻击",
                _ => "目标已离开攻击范围"
            };
        }
        if (fishing)
        {
            var phase = Wire.Text(reply, "fishingPhase").ToLowerInvariant();
            var rod = new RodFloat(target.Id, id, phase);
            View = View with { Fishing = rod };
            return rod.Caption;
        }
        if (target.Kind == ActorKind.Npc)
        {
            return $"{target.Name}    {Wire.Text(reply["dialogue"], "text")}";
        }
        if (reply["harvest"] is { } harvest)
        {
            return $"{target.Name}  ·  获得 {harvest["quantity"]} 份，已放入背包";
        }
        return $"已抵达矿洞第 {reply["mineFloor"]} 层";
    }

    public async Task RetryWaveAsync()
    {
        var receipt = await scene!.CallAsync(GateOperation.RetryWave, new()
        {
            ["version"] = Entry.Version, ["requestId"] = RequestId(), ["retryToken"] = View.Combat!.RetryToken
        }, stop);
        View = SceneSnapshot.Read(receipt, Entry) ?? throw Wire.Missing("version");
        pending.Clear();
    }
}
