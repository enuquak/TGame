using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record SceneEntity(string Id, string Kind, string Name, double X, double Y, int? Hp, int? MaxHp)
{
    public string? SpawnKey { get; init; }
    public DeepFishingView? DeepFishing { get; init; }
    public bool WaveTarget { get; init; }
    public JsonObject? Properties { get; init; }

    internal static SceneEntity Read(JsonNode? node) => new(
        Wire.Id(node, "id").ToString(), Wire.Text(node, "kind"), Wire.Text(node, "name"),
        Coordinate(node, "x"), Coordinate(node, "y"), node?["hp"]?.GetValue<int>(), node?["maxHp"]?.GetValue<int>())
    {
        SpawnKey = node?["spawnKey"]?.GetValue<string>(),
        Properties = node?["properties"]?.DeepClone().AsObject(),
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
    public long Frame { get; init; }
    public RodFloat? Fishing { get; init; }
    public bool? Raining { get; init; }
    public DockMarkerView? DockBoard { get; init; }
    public int? MineFloor { get; init; }
    internal bool InLowerMine => MineFloor == 2;

    internal static SceneSnapshot? Read(JsonObject data, Admission expected, SceneSnapshot? previous = null)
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
        var baseline = data["baseFrame"]?.GetValue<long>() ?? throw Wire.Missing("baseFrame");
        var actors = new Dictionary<string, SceneEntity>();
        if (baseline != 0)
        {
            if (previous?.Frame != baseline || previous.Version != version || previous.Self.Id != selfId)
            {
                return null;
            }
            foreach (var actor in previous.Entities)
            {
                actors.Add(actor.Id, actor);
            }
            var removed = data["removed"]?.AsArray() ?? throw Wire.Missing("removed");
            foreach (var id in removed)
            {
                actors.Remove(id!.GetValue<string>());
            }
        }

        var changed = new HashSet<string>();
        foreach (var node in list)
        {
            var actor = SceneEntity.Read(node);
            if (!changed.Add(actor.Id))
            {
                throw new InvalidDataException("场景中出现重复实体。");
            }
            actors[actor.Id] = actor;
        }

        var deaths = data["deaths"]?.AsArray().Select(id => id!.GetValue<string>()).ToArray() ?? [];
        var self = actors.GetValueOrDefault(selfId) ?? throw Wire.Missing("selfId");
        return new(scene, version, kind, Wire.Text(data, "name"), self, actors.Values.ToArray(), deaths)
        {
            Frame = data["frame"]?.GetValue<long>() ?? throw Wire.Missing("frame"),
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
