using System.Text.Json.Nodes;

namespace TGame.Client;

public partial class SceneView
{
    private string? selectedId;
    private string? deathMessage;
    private SceneEntity? pendingAttack;
    private bool acting;
    private string? actionMessage;
    private readonly Dictionary<string, string> pendingActions = new(StringComparer.Ordinal);
    private SceneEntity? Selected => snapshot?.Entities.FirstOrDefault(actor => actor.Id == selectedId)
        ?? (pendingAttack?.Id == selectedId ? pendingAttack : null);
    private static bool CanSelect(SceneEntity entity) => IsPassage(entity) || entity.Kind is "tree" or "grass" or "fish" or "ore" or FishingKind or "npc" or "monster";
    private static bool IsPassage(SceneEntity actor) => actor.Kind is "rockfall" or "mine-descent" or "mine-ladder";
    private string ActionLabel(SceneEntity target)
    {
        if (target.Kind == FishingKind)
        {
            return FloatFor(target) switch
            {
                { Phase: "settling" } => "确认入包",
                { CanReel: true } => "收竿",
                _ => "抛竿"
            };
        }
        if (pendingActions.ContainsKey(target.Id))
        {
            return "重试确认";
        }

        return target.Kind switch
        {
            "npc" => "交谈",
            "monster" => "攻击",
            "ore" => "采矿",
            "rockfall" => "用铜镐敲开并下井",
            "mine-descent" => "下到第二层",
            "mine-ladder" => "沿木梯回一层",
            _ => "采集"
        };
    }

    private static string DescribeAttack(JsonObject reply, SceneEntity target)
    {
        var reason = Wire.Text(reply, "reason");
        return reason switch
        {
            "killed" => $"已击败 {target.Name}，生命 0/{reply["maxHp"]}。",
            "hit" => $"命中 {target.Name}，剩余生命 {reply["hp"]}/{reply["maxHp"]}。",
            "dead" => $"{target.Name} 已倒下。",
            "out_of_range" => "距离太远，请走近再攻击。",
            "cooldown" => "攻击冷却中。",
            "target_unavailable" => "目标已离开视野。",
            _ => $"攻击未生效（{reason}）。"
        };
    }

    private void SelectActor(SceneEntity actor, bool self)
    {
        if (!self && CanSelect(actor))
        {
            selectedId = actor.Id;
            actionMessage = null;
        }
    }

    private void ClearActions()
    {
        selectedId = null;
        actionMessage = null;
        pendingActions.Clear();
        pendingAttack = null;
        deathMessage = null;
    }

    private async Task ActAsync(Admission entry, SceneEntity target)
    {
        if (acting || choosing || Down || entry != activeEntry || Selected?.Id != target.Id || !CanTravel)
        {
            return;
        }
        if (DeepFishingRestriction(target) is { } condition)
        {
            actionMessage = condition;
            return;
        }

        acting = true;
        var line = FloatFor(target);
        var reel = line?.CanReel == true;
        if (reel)
        {
            pendingActions[target.Id] = line!.RequestId;
            SavePendingReel(target.Id, new RodFloat(target.Id, line.RequestId, "settling"));
        }
        if (!pendingActions.TryGetValue(target.Id, out var requestId))
        {
            requestId = Guid.NewGuid().ToString("N");
            pendingActions.Add(target.Id, requestId);
        }

        actionMessage = "正在等待场景确认…";
        try
        {
            bool attacking = target.Kind == "monster";
            if (attacking)
            {
                pendingAttack = target;
            }

            var command = new JsonObject
            {
                ["targetId"] = target.Id, ["version"] = entry.Version, ["requestId"] = requestId
            };
            if (target.Kind == FishingKind)
            {
                command["fishing"] = reel ? "Reel" : "Cast";
            }
            var reply = await scene!.CallAsync(attacking ? "attack" : "interact", command, lifetime.Token);
            if (entry != activeEntry ||
                keyboard is null ||
                transferring ||
                lifetime.IsCancellationRequested)
            {
                return;
            }

            if (Wire.Text(reply, "requestId") != requestId ||
                Wire.Text(reply, "targetId") != target.Id ||
                Wire.Text(reply, "version") != entry.Version)
            {
                throw new InvalidDataException("场景动作回执不匹配。");
            }

            if (attacking)
            {
                pendingActions.Remove(target.Id);
                pendingAttack = null;
                actionMessage = DescribeAttack(reply, target);
                if (reply["accepted"]!.GetValue<bool>() && reply["hit"]!.GetValue<bool>())
                {
                    bool dead = reply["dead"]!.GetValue<bool>();
                    Play("attack", snapshot!.Self);
                    if (dead)
                    {
                        await ReadStoryAsync(entry);
                        if (entry == activeEntry && panels is not null)
                        {
                            await panels.RefreshQuestsAsync();
                        }
                    }
                }
                return;
            }

            if (target.Kind == FishingKind)
            {
                var phase = Wire.Text(reply, "fishingPhase").ToLowerInvariant();
                if (reel && phase != "settling")
                {
                    SavePendingReel(target.Id, null);
                }
                if (!reel || snapshot!.Fishing is not { CanReel: true } active || active.RequestId == requestId)
                {
                    snapshot = snapshot! with { Fishing = new RodFloat(target.Id, requestId, phase) };
                }
                pendingActions.Remove(target.Id);
                if (phase != "caught" || reply["harvest"] == null)
                {
                    actionMessage = null;
                    return;
                }
            }
            if (IsPassage(target))
            {
                var floor = reply["mineFloor"]?.GetValue<int>() ?? throw Wire.Missing("mineFloor");
                pendingActions.Remove(target.Id);
                actionMessage = floor == 2 ? "已下到暗泉二层。" : "已回到暗泉一层。";
                return;
            }
            if (reply["pending"]!.GetValue<bool>())
            {
                actionMessage = target.Kind == "npc" ? "交谈已受理，等待任务确认。" : "已受理，等待入包确认。可按原请求重试。";
                return;
            }

            pendingActions.Remove(target.Id);
            if (target.Kind == "npc")
            {
                actionMessage = $"{target.Name}：「{Wire.Text(reply["dialogue"], "text")}」";
            }
            else
            {
                var harvest = reply["harvest"];
                var item = Wire.Text(harvest, "itemId");
                var name = panels?.ItemName(item) ?? item;
                actionMessage = target.Kind == FishingKind
                    ? $"钓到{name} ×{harvest!["quantity"]}，背包共 {harvest["balanceAfter"]}。"
                    : $"已获得 {name} × {harvest!["quantity"]}，背包共 {harvest["balanceAfter"]}。";
            }

            if (panels is not null)
            {
                await panels.RefreshAsync();
            }
        }
        catch (GateRejectedException ex) when (ex.Message is not ("Unavailable" or "DeadlineExceeded"))
        {
            if (reel && entry == activeEntry && !transferring &&
                ex.Message is "FailedPrecondition" or "AlreadyExists" or "InvalidArgument")
            {
                SavePendingReel(target.Id, null);
                pendingActions.Remove(target.Id);
            }
            // 距离拒绝也可能发生在原结算待确认时，保留原号供走近后重试。
            if (ex.Message is "ResourceExhausted" or "InvalidArgument" or "AlreadyExists")
            {
                pendingActions.Remove(target.Id);
            }
            actionMessage = ex.Message switch
            {
                "OutOfRange" => "距离太远，请走近目标。",
                "NotFound" => "目标已离开视野。",
                "ResourceExhausted" => "本轮资源已耗尽。",
                "FailedPrecondition" when target.Kind == FishingKind => "本次鱼线已失效，请走近钓点重新抛竿。",
                "FailedPrecondition" when target.Kind == "rockfall" => "岩障需要铜镐。在河湾菜圃用铜锭打造一把再来。",
                "FailedPrecondition" => "场景版本已更新。",
                _ => $"操作被拒绝（{ex.Message}）。"
            };
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            actionMessage = $"结果待确认，可按原请求重试（{ex.Message}）。";
        }
        finally
        {
            acting = false;
        }
    }
}
