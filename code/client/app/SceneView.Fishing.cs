using System.Text.Json.Nodes;
using Microsoft.JSInterop;

namespace TGame.Client;

public sealed record RodFloat(string TargetId, string RequestId, string Phase)
{
    internal static RodFloat? Read(JsonNode? value) => value == null ? null : new(
        Wire.Id(value, "targetId").ToString(), Wire.Text(value, "requestId"), Wire.Text(value, "phase").ToLowerInvariant());

    internal bool CanReel => Phase is "waiting" or "bite" or "settling";

    internal string Caption => Phase switch
    {
        "waiting" => "浮漂轻晃 · 等待咬钩",
        "bite" => "！咬钩了 · 现在收竿",
        "early" => "收早了 · 可以重抛",
        "escaped" => "鱼已脱钩 · 可以重抛",
        "settling" => "等待入包确认",
        "caught" => "鱼已入包",
        "empty" => "钓点已空 · 等待补充",
        _ => throw new InvalidDataException("未知的浮漂状态。")
    };
}

public partial class SceneView
{
    private const string FishingKind = "fishing";
    private RodFloat? pendingReel;
    private string ReelStorageKey => $"tgame.fishing.{Entry.BaseId}";

    // 标签页只记本人的目标和请求号。领奖资格、库存与结果均由场景和 Base 核对。
    private void RestorePendingReel()
    {
        try
        {
            var saved = ((IJSInProcessRuntime)JS).Invoke<string?>("sessionStorage.getItem", ReelStorageKey);
            if (saved?.Split('/', 2) is [{ Length: > 0 } target, { Length: > 0 } request])
            {
                pendingReel = new RodFloat(target, request, "settling");
            }
        }
        catch (JSException)
        {
            // 标签页存储可能被浏览器禁用。
        }
    }

    private void SavePendingReel(RodFloat? reel)
    {
        pendingReel = reel;
        try
        {
            var browser = (IJSInProcessRuntime)JS;
            if (reel == null)
            {
                browser.InvokeVoid("sessionStorage.removeItem", ReelStorageKey);
            }
            else
            {
                browser.InvokeVoid("sessionStorage.setItem", ReelStorageKey, $"{reel.TargetId}/{reel.RequestId}");
            }
        }
        catch (JSException)
        {
            // 当前组件仍可跨切场保留原号。
        }
    }

    private RodFloat? FloatFor(SceneEntity actor)
    {
        if (pendingReel?.TargetId == actor.Id)
        {
            return pendingReel;
        }
        return snapshot?.Fishing is { } line && line.TargetId == actor.Id ? line : null;
    }

    private bool NearRod(SceneEntity actor) => snapshot is { } view &&
        DistanceSquared(view.Self, actor.X, actor.Y) <= (double)activeEntry.InteractionRadius * activeEntry.InteractionRadius;

    private SceneEntity? ActionTarget => Selected ?? (FindNearby()?.Actor is { Kind: FishingKind } rod ? rod : null);

    private Task UseTargetAsync(Admission entry, SceneEntity target)
    {
        SelectActor(target, false);
        return ActAsync(entry, target);
    }
}
