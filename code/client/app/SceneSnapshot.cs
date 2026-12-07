using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record SceneEntity(string Id, string Kind, string Name, double X, double Y, int? Hp, int? MaxHp)
{
    public string? SpawnKey { get; init; }
    public DeepFishingView? DeepFishing { get; init; }
    public bool WaveTarget { get; init; }

    internal static SceneEntity Read(JsonNode? node) => new(
        Wire.Id(node, "id").ToString(), Wire.Text(node, "kind"), Wire.Text(node, "name"),
        Coordinate(node, "x"), Coordinate(node, "y"), node?["hp"]?.GetValue<int>(), node?["maxHp"]?.GetValue<int>())
    {
        SpawnKey = node?["spawnKey"]?.GetValue<string>(),
        DeepFishing = DeepFishingView.Read(node?["deepFishing"]),
        WaveTarget = node?["waveTarget"]?.GetValue<bool>() == true
    };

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

public sealed partial record SceneSnapshot(string SceneId, string Version, string Kind, string Name,
    SceneEntity Self, IReadOnlyList<SceneEntity> Entities, IReadOnlyList<string> Deaths)
{
    public const string World = "World";
    public const string Dungeon = "Dungeon";
    public RodFloat? Fishing { get; init; }
    public bool? Raining { get; init; }
    public DockMarkerView? DockBoard { get; init; }
    public int? MineFloor { get; init; }
    internal bool InLowerMine => MineFloor == 2;

    internal static SceneSnapshot? Read(JsonObject data, Admission expected)
    {
        var scene = Wire.Text(data, "sceneId");
        var version = Wire.Text(data, "version");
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

        var deaths = data["deaths"]?.AsArray().Select(id => id!.GetValue<string>()).ToArray() ?? [];
        return new(scene, version, kind, Wire.Text(data, "name"), self ?? throw Wire.Missing("selfId"), entities, deaths)
        {
            ChallengeId = expected.IsYard ? null : data["encounter"]?["challengeId"]?.GetValue<string>(),
            EncounterCompleted = !expected.IsYard && data["encounter"]?["completed"]?.GetValue<bool>() == true,
            Encounter = expected.IsYard ? null : ReadEncounter(data),
            MineFloor = kind == Dungeon && !expected.IsYard ? data["mineFloor"]?.GetValue<int>() : null,
            Raining = kind == World ? data["raining"]?.GetValue<bool>() : null,
            DockBoard = kind == World ? DockMarkerView.Read(data["dockBoard"]) : null,
            Combat = expected.IsYard ? null : ReadCombat(data["combat"]),
            Fishing = RodFloat.Read(data["fishing"])
        };
    }
}
