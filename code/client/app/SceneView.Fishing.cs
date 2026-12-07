using System.Text.Json.Nodes;
using Microsoft.JSInterop;

namespace TGame.Client;

public sealed record RodFloat(string TargetId, string RequestId, string Phase)
{
    public string? DeepWaterItem { get; init; }

    internal static RodFloat? Read(JsonNode? value) => value == null ? null : new(
        Wire.Id(value, "targetId").ToString(), Wire.Text(value, "requestId"), Wire.Text(value, "phase").ToLowerInvariant())
        { DeepWaterItem = value["deepWaterItem"]?.GetValue<string>() };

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
    private readonly Dictionary<string, RodFloat> pendingReels = new(StringComparer.Ordinal);
    private string ReelStorageKey => $"tgame.fishing.{Entry.BaseId}";

    // 标签页只记本人的目标和请求号。领奖资格、库存与结果均由场景和 Base 核对。
    private void RestorePendingReel()
    {
        try
        {
            var saved = ((IJSInProcessRuntime)JS).Invoke<string?>("sessionStorage.getItem", ReelStorageKey);
            // 旧标签页只有一行，新标签页按钓点各保留一笔。
            foreach (var row in (saved ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (row.Split('/', 2) is [{ Length: > 0 } target, { Length: > 0 } request])
                {
                    pendingReels[target] = new RodFloat(target, request, "settling");
                }
            }
        }
        catch (JSException)
        {
            // 标签页存储可能被浏览器禁用。
        }
    }

    private void SavePendingReel(string target, RodFloat? reel)
    {
        if (reel == null)
        {
            pendingReels.Remove(target);
        }
        else
        {
            pendingReels[target] = reel;
        }
        try
        {
            var browser = (IJSInProcessRuntime)JS;
            if (pendingReels.Count == 0)
            {
                browser.InvokeVoid("sessionStorage.removeItem", ReelStorageKey);
            }
            else
            {
                var rows = pendingReels.Values.Select(value => $"{value.TargetId}/{value.RequestId}");
                browser.InvokeVoid("sessionStorage.setItem", ReelStorageKey, string.Join('\n', rows));
            }
        }
        catch (JSException)
        {
            // 当前组件仍可跨切场保留原号。
        }
    }

    private RodFloat? FloatFor(SceneEntity actor)
    {
        if (pendingReels.TryGetValue(actor.Id, out var pendingReel))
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
