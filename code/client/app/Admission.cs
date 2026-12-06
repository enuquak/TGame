using System.Text.Json;
using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record Role(JsonNode Id, string Name)
{
    internal static Role Read(JsonNode? data) => new(Wire.Id(data, "id"), Wire.Text(data, "name"));
}

public sealed record Admission(string Ticket, string BaseId, string SoulId, string SceneId, string Version, string Kind, string Name)
{
    public sealed record MapPoint(int X, int Y);
    public MapPoint? TravelPoint { get; init; }
    public int InteractionRadius { get; init; }

    internal static Admission Read(JsonObject data) => new(
        Wire.Text(data, "ticket"), Wire.Id(data, "baseId").ToString(), Wire.Text(data, "soulId"),
        Wire.Text(data, "sceneId"), Wire.Text(data, "version"),
        Wire.Text(data, "kind"), Wire.Text(data, "name"))
    {
        TravelPoint = data["travelPoint"] is JsonObject point
            ? new MapPoint(point["x"]!.GetValue<int>(), point["y"]!.GetValue<int>()) : null,
        InteractionRadius = data["interactionRadius"]?.GetValue<int>() ?? 0
    };
}

internal static class Wire
{
    public static InvalidDataException Missing(string field) => new($"Gate 回报字段无效（{field}）。");

    public static JsonNode Id(JsonNode? data, string field)
    {
        var id = data?[field];
        if (id?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number) || string.IsNullOrWhiteSpace(id.ToString()))
        {
            throw Missing(field);
        }
        return id;
    }

    public static string Text(JsonNode? data, string field)
    {
        var value = data?[field]?.GetValue<string>();
        return string.IsNullOrWhiteSpace(value) ? throw Missing(field) : value;
    }
}
