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

public sealed record Interaction(string Message, bool QuestChanged = false, bool Defeated = false);

public sealed partial class GameSession
{
    private readonly Dictionary<string, (string Id, FishingAction Fishing)> pending = [];

    // 收竿可能已经扣掉鱼群库存。切场后回到原钓点仍需按原号确认入包。
    private void ClearSceneActions()
    {
        foreach (var (target, action) in pending)
        {
            if (action.Fishing != FishingAction.Reel)
            {
                pending.Remove(target);
            }
        }
    }

    public bool PendingAction(string target) => pending.ContainsKey(target);

    public bool Near(Admission.MapPoint? point) =>
        point != null && DistanceSquared(point.X, point.Y) <= Entry.InteractionRadius * Entry.InteractionRadius;

    public double DistanceSquared(double x, double y)
    {
        var dx = View.Self.X - x;
        var dy = View.Self.Y - y;
        return dx * dx + dy * dy;
    }

    public async Task<Interaction> InteractAsync(SceneEntity target)
    {
        if (!pending.TryGetValue(target.Id, out var action))
        {
            action = (RequestId(), FishingAction.None);
            if (target.Kind == ActorKind.Fishing)
            {
                action = View.Fishing is { CanReel: true } line && line.TargetId == target.Id
                    ? (line.RequestId, FishingAction.Reel)
                    : (action.Id, FishingAction.Cast);
            }
            pending.Add(target.Id, action);
        }

        var (id, fishing) = action;
        var command = new JsonObject
        {
            ["version"] = Entry.Version, ["targetId"] = target.Id, ["requestId"] = id
        };
        if (fishing != FishingAction.None)
        {
            command["fishing"] = fishing.ToString();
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
            return new("正在结算，重复操作可确认结果。");
        }
        pending.Remove(target.Id);

        if (op == GateOperation.Attack)
        {
            var message = Wire.Text(reply, "reason") switch
            {
                "killed" or "dead" => $"{target.Name} 已倒下",
                "hit" => $"{target.Name}  ·  剩余生命 {reply["hp"]}/{reply["maxHp"]}",
                "cooldown" => "稍等片刻再攻击",
                _ => "目标已离开攻击范围"
            };
            bool killed = reply["dead"]?.GetValue<bool>() == true;
            return new(message, killed, killed);
        }
        if (fishing != FishingAction.None)
        {
            var phase = Wire.Text(reply, "fishingPhase").ToLowerInvariant();
            var rod = new RodFloat(target.Id, id, phase);
            View = View with { Fishing = rod };
            if (phase != "caught")
            {
                return new(rod.Caption);
            }
        }
        if (target.Kind == ActorKind.Npc)
        {
            return new($"{target.Name}    {Wire.Text(reply["dialogue"], "text")}", true);
        }
        if (reply["harvest"] is { } harvest)
        {
            var item = Wire.Text(harvest, "itemId");
            var items = catalog ?? (await InventoryAsync()).Catalog;
            var name = items.Names.GetValueOrDefault(item, item);
            var verb = fishing == FishingAction.Reel ? "钓到" : "获得";
            return new($"{verb}{name} × {harvest["quantity"]}    背包共 {harvest["balanceAfter"]}", true);
        }
        return new($"已抵达矿洞第 {reply["mineFloor"]} 层");
    }

    public async Task RetryWaveAsync()
    {
        var receipt = await WriteAsync(scene!, GateOperation.RetryWave, new()
        {
            ["version"] = Entry.Version, ["retryToken"] = View.Combat!.RetryToken
        });
        View = SceneSnapshot.Read(receipt, Entry) ?? throw Wire.Missing("version");
        pending.Clear();
    }
}
