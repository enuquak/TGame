using System.Text.Json.Nodes;

namespace TGame.Client;

public partial class SceneView
{
    private string? selectedId;
    private bool acting;
    private string? actionMessage;
    private readonly Dictionary<string, string> pendingActions = new(StringComparer.Ordinal);
    private SceneEntity? Selected => snapshot?.Entities.FirstOrDefault(actor => actor.Id == selectedId);
    private static bool CanSelect(SceneEntity entity) => entity.Kind is "tree" or "grass" or "fish" or "npc";
    private string ActionLabel(SceneEntity target)
    {
        if (pendingActions.ContainsKey(target.Id))
        {
            return "重试确认";
        }

        return target.Kind == "npc" ? "交谈" : "采集";
    }

    private void SelectTarget(string id)
    {
        selectedId = id;
        actionMessage = null;
    }

    private void ClearActions()
    {
        selectedId = null;
        actionMessage = null;
        pendingActions.Clear();
    }

    private async Task ActAsync(Admission entry, SceneEntity target)
    {
        if (acting || entry != activeEntry || Selected?.Id != target.Id || !CanTravel)
        {
            return;
        }

        acting = true;
        if (!pendingActions.TryGetValue(target.Id, out var requestId))
        {
            requestId = Guid.NewGuid().ToString("N");
            pendingActions.Add(target.Id, requestId);
        }

        actionMessage = "正在等待场景确认…";
        try
        {
            var reply = await scene!.CallAsync("interact", new JsonObject
            {
                ["targetId"] = target.Id, ["version"] = entry.Version, ["requestId"] = requestId
            }, lifetime.Token);
            if (entry != activeEntry)
            {
                return;
            }

            if (Wire.Text(reply, "requestId") != requestId ||
                Wire.Text(reply, "targetId") != target.Id ||
                Wire.Text(reply, "version") != entry.Version)
            {
                throw new InvalidDataException("场景动作回执不匹配。");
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
                actionMessage = $"已获得 {name} × {harvest!["quantity"]}，背包共 {harvest["balanceAfter"]}。";
            }

            if (panels is not null)
            {
                await panels.RefreshAsync();
            }
        }
        catch (GateRejectedException ex) when (ex.Message is not ("Unavailable" or "DeadlineExceeded"))
        {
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
