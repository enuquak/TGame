using System.Text.Json;
using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record Role(JsonNode Id, string Name)
{
    internal static Role Read(JsonNode? data) => new(Wire.Id(data, "id"), Wire.Text(data, "name"));
}

public sealed record Admission(string Ticket, string BaseId, string SoulId, string SceneId, long Version, string Kind, string Name)
{
    internal static Admission Read(JsonObject data) => new(
        Wire.Text(data, "ticket"), Wire.Id(data, "baseId").ToString(), Wire.Id(data, "soulId").ToString(),
        Wire.Id(data, "sceneId").ToString(), data["version"]?.GetValue<long>() ?? throw Wire.Missing("version"),
        Wire.Text(data, "kind"), Wire.Text(data, "name"));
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
