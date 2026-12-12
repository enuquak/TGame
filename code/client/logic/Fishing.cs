using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record RodFloat(string TargetId, string RequestId, string Phase)
{
    public string? DeepWaterItem { get; init; }

    internal static RodFloat? Read(JsonNode? value) => value == null ? null : new(
        Wire.Id(value, "targetId").ToString(), Wire.Text(value, "requestId"), Wire.Text(value, "phase").ToLowerInvariant())
        { DeepWaterItem = value["deepWaterItem"]?.GetValue<string>() };

    public bool CanReel => Phase is "waiting" or "bite" or "settling";

    public string Caption => Phase switch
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

public sealed record DeepFishingView(string SunnyItem, string RainItem)
{
    internal static DeepFishingView? Read(JsonNode? value) => value == null ? null :
        new(Wire.Text(value, "sunnyItem"), Wire.Text(value, "rainItem"));

    public string? OfferedItem(bool? raining) => raining switch
    {
        true => RainItem,
        false => SunnyItem,
        null => null
    };
}
