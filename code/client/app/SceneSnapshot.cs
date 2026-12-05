using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record SceneEntity(string Id, string Kind, string Name, double X, double Y)
{
    internal static SceneEntity Read(JsonNode? node) => new(
        Wire.Id(node, "id").ToString(), Wire.Text(node, "kind"), Wire.Text(node, "name"),
        Coordinate(node, "x"), Coordinate(node, "y"));

    private static double Coordinate(JsonNode? node, string field)
    {
        var coordinate = node?[field]?.GetValue<double>();
        if (!coordinate.HasValue || !double.IsFinite(coordinate.Value))
        {
            throw Wire.Missing(field);
        }
        return coordinate.Value;
    }
}

public sealed record SceneSnapshot(string SceneId, long Version, string Kind, string Name,
    SceneEntity Self, IReadOnlyList<SceneEntity> Entities)
{
    public const string World = "World";
    public const string Dungeon = "Dungeon";

    internal static SceneSnapshot? Read(JsonObject data, Admission expected)
    {
        var scene = Wire.Id(data, "sceneId").ToString();
        var version = data["version"]?.GetValue<long>() ?? throw Wire.Missing("version");
        if (scene != expected.SceneId || version != expected.Version)
        {
            return null;
        }

        var kind = Wire.Text(data, "kind");
        if (kind is not (World or Dungeon) || kind != expected.Kind)
        {
            throw Wire.Missing("kind");
        }

        var selfId = Wire.Id(data, "selfId").ToString();
        var list = data["entities"]?.AsArray() ?? throw Wire.Missing("entities");
        var entities = list.Select(SceneEntity.Read).ToArray();
        var ids = new HashSet<string>();
        SceneEntity? self = null;
        foreach (var entity in entities)
        {
            if (!ids.Add(entity.Id))
            {
                throw new InvalidDataException("场景中出现重复实体。");
            }
            if (entity.Id == selfId)
            {
                self = entity;
            }
        }

        return new(scene, version, kind, Wire.Text(data, "name"), self ?? throw Wire.Missing("selfId"), entities);
    }
}
