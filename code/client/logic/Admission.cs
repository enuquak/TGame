using System.Text.Json;
using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record Role(JsonNode Id, string Name)
{
    public static Role Read(JsonNode? data) => new(Wire.Id(data, "id"), Wire.Text(data, "name"));
}

public sealed record Admission(string Ticket, string BaseId, string SoulId, string SceneId, string Version, string Kind, string Name)
{
    public sealed record MapPoint(int X, int Y);
    public MapPoint? TravelPoint { get; init; }
    public MapPoint? FarmPoint { get; init; }
    public string? YardOwner { get; init; }
    public IReadOnlyList<MapPoint> YardPlots { get; init; } = [];
    public MapPoint? YardExtent { get; init; }
    public IReadOnlyList<MapPoint> BlockedCells { get; init; } = [];
    public bool IsYard => Kind == SceneSnapshot.Dungeon && !string.IsNullOrEmpty(YardOwner);
    public bool IsYardGuest => IsYard && YardOwner != BaseId;
    public MapPoint? GatePoint => TravelPoint ?? (IsYard ? YardDoor : null);
    private static readonly MapPoint YardDoor = new(0, 0);
    public int InteractionRadius { get; init; }

    private static MapPoint? ReadPoint(JsonNode? point) => point is null ? null :
        new(point["x"]?.GetValue<int>() ?? throw Wire.Missing("x"), point["y"]?.GetValue<int>() ?? throw Wire.Missing("y"));

    private static MapPoint[] ReadCells(JsonObject data, string key)
    {
        var cells = data[key]?.AsArray();
        return cells?.Select(point => ReadPoint(point) ?? throw Wire.Missing(key)).ToArray() ?? [];
    }

    public static Admission Read(JsonObject data) => new(
        Wire.Text(data, "ticket"), Wire.Id(data, "baseId").ToString(), Wire.Text(data, "soulId"),
        Wire.Text(data, "sceneId"), Wire.Text(data, "version"),
        Wire.Text(data, "kind"), Wire.Text(data, "name"))
    {
        TravelPoint = ReadPoint(data["travelPoint"]),
        FarmPoint = ReadPoint(data["farmPoint"]),
        YardOwner = data["yardOwner"]?.GetValue<string>(),
        YardPlots = ReadCells(data, "yardPlots"),
        YardExtent = ReadPoint(data["yardExtent"]),
        BlockedCells = ReadCells(data, "blockedCells"),
        InteractionRadius = data["interactionRadius"]?.GetValue<int>() ?? 0
    };
}

public static class Wire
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
