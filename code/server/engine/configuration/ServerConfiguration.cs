using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Linq;
using TGame.Server.Engine;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace TGame;

/// <summary>统一加载、校验并持有服务器配置及连接规则，由宿主注册为 IoC 单例。</summary>
public sealed partial class ServerConfiguration
{
    public const string FileName = "server.yaml";
    public const string IncludeKey = "include";
    public const string RunDirectoryKey = "runDirectory";
    public const string SectionName = "connections";
    private const int MaximumNodeDepth = 64;
    private const int DefaultLogicThreadQueueCapacity = 1024;
    private readonly IReadOnlyDictionary<ProcessType, IReadOnlyList<ProcessType>> targets;

    public string Environment { get; }
    public string RunDirectory { get; }
    public ServerLogLevel LoggingMinimumLevel { get; }
    public int LogicThreadQueueCapacity { get; }
    public EntityStorageOptions? EntityStorage { get; }
    public EntitySaveOptions? EntitySave { get; }
    public MongoStorageSettings? Mongo { get; }
    public RedisStorageSettings? Redis { get; }
    public ZooKeeperOptions ZooKeeperOptions { get; }
    public IdGeneratorOptions Identifiers { get; }
    public ServerGroup Group { get; }
    public IReadOnlyDictionary<string, SceneDefinition> Scenes { get; }
    public SceneSpaceOptions SceneSpace { get; }
    public SceneDefinition? MainScene { get; }
    public SceneDefinition? DefaultDungeon { get; }
    public IReadOnlyDictionary<string, string> Items { get; }

    public static string ConfigurationPath => Path.Combine("code", "server", "config", FileName);
    public string SourcePath { get; }

    public ServerConfiguration(string path)
    {
        SourcePath = Path.GetFullPath(path);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var root = Load(SourcePath, new HashSet<string>(comparer));
        var document = Bind(root, SourcePath);
        Environment = document.Environment;
        RunDirectory = document.RunDirectory;
        LoggingMinimumLevel = document.LoggingMinimumLevel;
        LogicThreadQueueCapacity = document.LogicThreadQueueCapacity;
        EntityStorage = document.EntityStorage;
        EntitySave = document.EntitySave;
        EntitySave?.Validate();
        if (EntitySave is not null && EntityStorage is null)
        {
            throw new InvalidDataException("Periodic entity saving requires entityStorage.");
        }
        EntityStorage?.Validate();
        Mongo = document.Mongo;
        Redis = document.Redis;
        ZooKeeperOptions = document.ZooKeeperOptions;

        if (string.IsNullOrWhiteSpace(Environment) || !Enum.IsDefined(LoggingMinimumLevel))
        {
            throw new InvalidDataException("Specify an environment and a loggingMinimumLevel of DEBUG, INFO or ERROR.");
        }

        ValidateRunDirectory(RunDirectory);
        if (LogicThreadQueueCapacity <= 0)
        {
            throw new InvalidDataException("logicThreadQueueCapacity must be positive.");
        }

        if (ZooKeeperOptions is null)
        {
            throw new InvalidDataException("Missing zooKeeperOptions configuration.");
        }

        Identifiers = new IdGeneratorOptions { WorkerRootPath = ZooKeeperOptions.WorkerRootPath };
        try
        {
            ZooKeeperOptions.Validate();
            Identifiers.Validate();
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("Invalid zooKeeperOptions configuration.", error);
        }

        Group = new ServerGroup(document.Processes);
        targets = ValidateTargets(ParseTargets(document.Connections));
        SceneSpace = document.SceneSpace ?? throw new InvalidDataException("sceneSpace cannot be null.");
        SceneSpace.Validate();
        Levels = ParseLevels(document.Levels, root.Children.ContainsKey("levels"), SceneSpace.AttackDamage);
        if (document.Items is null || document.Items.Any(item =>
            string.IsNullOrWhiteSpace(item.Key) || item.Key.Trim() != item.Key || string.IsNullOrWhiteSpace(item.Value)))
        {
            throw new InvalidDataException("Each item requires an exact ID and a display name.");
        }

        Items = new ReadOnlyDictionary<string, string>(document.Items);
        Activities = ParseActivities(document.Activities, Items);
        MarketRecoverySeconds = document.MarketRecoverySeconds;
        if (MarketRecoverySeconds <= 0)
        {
            throw new InvalidDataException("marketRecoverySeconds must be positive.");
        }
        MarketCurrency = document.MarketCurrency;
        if (MarketCurrency is not null && !Items.ContainsKey(MarketCurrency))
        {
            throw new InvalidDataException("marketCurrency must reference a catalog item.");
        }
        WelcomeMail = document.WelcomeMail;
        WelcomeMail?.Validate(Items);
        MonsterTemplates = ParseTemplates(document.MonsterTemplates);
        Scenes = ParseScenes(document.Scenes);
        if (root.Children.ContainsKey("dock"))
        {
            Dock = ParseDock(document.Dock);
        }
        if (root.Children.ContainsKey("farm"))
        {
            Farm = ParseFarm(document.Farm);
        }
        Encounters = ParseEncounters(document.Encounters);
        Stories = ParseStories(document.Stories);
        Quests = ParseQuests(document.Quests, Items, Scenes.Values);
        if (Scenes.Count > 0 || document.MainScene is not null)
        {
            if (document.MainScene is null ||
                !Scenes.TryGetValue(document.MainScene, out var mainScene) ||
                mainScene.Kind != SceneKind.World)
            {
                throw new InvalidDataException("mainScene must name a configured World scene.");
            }

            MainScene = mainScene;
        }

        FarmYard = FindFarmYard();
        if (document.DefaultDungeon is { } name)
        {
            if (!Scenes.TryGetValue(name, out var dungeon) || dungeon.Kind != SceneKind.Dungeon || dungeon.Yard != null)
            {
                throw new InvalidDataException("defaultDungeon must name a configured Dungeon scene.");
            }

            DefaultDungeon = dungeon;
        }
        else
        {
            var dungeons = Scenes.Values.Where(scene => scene.Kind == SceneKind.Dungeon && scene.Yard == null).Take(2).ToArray();
            if (dungeons.Length == 1)
            {
                DefaultDungeon = dungeons[0];
            }
        }
    }

    private IReadOnlyDictionary<string, SceneDefinition> ParseScenes(Dictionary<string, SceneDocument?> configured)
    {
        if (configured is null)
        {
            throw new InvalidDataException("scenes must be a mapping.");
        }

        var scenes = new Dictionary<string, SceneDefinition>(StringComparer.Ordinal);
        foreach (var (name, scene) in configured)
        {
            if (string.IsNullOrEmpty(name) ||
                char.IsWhiteSpace(name[0]) ||
                char.IsWhiteSpace(name[^1]) ||
                name.Any(char.IsControl))
            {
                throw new InvalidDataException($"Invalid scene name '{name}'.");
            }

            if (scene is null ||
                !Enum.TryParse<SceneKind>(scene.Kind, out var kind) ||
                !Enum.IsDefined(kind) ||
                kind.ToString() != scene.Kind)
            {
                throw new InvalidDataException($"Invalid or missing kind for scene '{name}'.");
            }

            if (!ServerProcess.TryParse(scene.Host, out var host) || host.Type != ProcessType.SceneSvr)
            {
                throw new InvalidDataException($"Scene '{name}' requires a canonical {nameof(ProcessType.SceneSvr)} host.");
            }

            var spawns = scene.Spawns ?? throw new InvalidDataException($"Invalid spawns in scene '{name}'.");
            var cells = scene.BlockedCells ?? throw new InvalidDataException($"Missing grid in scene '{name}'.");
            var blocked = cells.ToFrozenSet();
            bool Outside(GridCell cell) => Math.Abs((long)cell.X) > SceneSpace.HalfExtent ||
                Math.Abs((long)cell.Y) > SceneSpace.HalfExtent;
            if (blocked.Contains(default) || blocked.Any(Outside))
            {
                throw new InvalidDataException($"Invalid blocked cell in '{name}'.");
            }

            ValidateLayout(name, scene, Outside);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < spawns.Length; i++)
            {
                var spawn = spawns[i];
                if (spawn is null)
                {
                    throw new InvalidDataException($"Empty spawn in scene '{name}'.");
                }
                if (spawn.Template is { } template)
                {
                    if (spawn.Kind != SpawnKind.Monster || !MonsterTemplates.TryGetValue(template, out var monster))
                    {
                        throw new InvalidDataException($"Invalid monster template '{template}' for '{spawn.Key}'.");
                    }

                    spawn = spawn with { Name = monster.Name, Monster = monster };
                    spawns[i] = spawn;
                }
                spawn = CompilePlacement(name, scene, spawn);
                spawns[i] = spawn;
                spawn.Validate(name, keys);
                var origin = new GridCell(spawn.X, spawn.Y);
                if (Outside(origin) || blocked.Contains(origin))
                {
                    throw new InvalidDataException($"Spawn '{spawn.Key}' must occupy a walkable cell.");
                }

                if (spawn.Patrol is { } patrol && (spawn.Kind != SpawnKind.Monster || Outside(patrol) || blocked.Contains(patrol)))
                {
                    throw new InvalidDataException($"Invalid patrol cell for '{spawn.Key}'.");
                }
            }

            if (!Enum.IsDefined(scene.Access) || (kind != SceneKind.Dungeon && scene.Access != DungeonAccess.Shared))
            {
                throw new InvalidDataException($"Invalid access mode for '{name}'.");
            }
            if (scene.TravelPoint is { } point && (Outside(point) || blocked.Contains(point)))
            {
                throw new InvalidDataException($"场景 {name} 的传送点必须位于可行走格。");
            }
            var definition = new SceneDefinition(name, kind, scene.Host)
            {
                BlockedCells = blocked, Access = scene.Access, TravelPoint = scene.TravelPoint,
                Yard = ParseYard(name, kind, scene, blocked),
                Mine = MinePassages.Parse(kind, scene.Access, spawns, blocked)
            };
            if (definition is { Yard: not null, Mine: not null })
            {
                throw new InvalidDataException($"小院 {name} 不能配置分层矿道。");
            }
            if (spawns.Length > 0)
            {
                definition = definition with { Spawns = Array.AsReadOnly(spawns) };
            }
            scenes.Add(name, definition);
        }

        return new ReadOnlyDictionary<string, SceneDefinition>(scenes);
    }

    private static ConfigurationDocument Bind(YamlMappingNode root, string path)
    {
        var builder = new DeserializerBuilder();
        builder.WithNamingConvention(CamelCaseNamingConvention.Instance);
        builder.WithDuplicateKeyChecking();
        try
        {
            var value = builder.Build().Deserialize<ConfigurationDocument>(Serialize(root));
            if (value is null)
            {
                throw new InvalidDataException($"Empty configuration in {path}.");
            }

            return value;
        }
        catch (YamlException error)
        {
            throw new InvalidDataException($"Invalid configuration in {path}.", error);
        }
    }

    public string ResolveRunDirectory(string workingDirectory)
    {
        return Path.GetFullPath(RunDirectory, Path.GetFullPath(workingDirectory));
    }

    internal static void ValidateRunDirectory(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
        {
            throw new InvalidDataException("runDirectory must be a nonempty relative path from the working directory.");
        }
    }

    private static YamlMappingNode Load(string path, HashSet<string> loading)
    {
        if (!loading.Add(path))
        {
            throw new InvalidDataException($"Circular configuration include: {path}.");
        }

        try
        {
            using var input = File.OpenText(path);
            var stream = new YamlStream();
            stream.Load(input);
            if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode document)
            {
                throw new InvalidDataException($"Configuration must contain one YAML mapping document: {path}.");
            }

            if (string.Equals(Path.GetFileName(path), "levels.yaml", StringComparison.OrdinalIgnoreCase) &&
                (document.Children.Count != 1 || !document.Children.ContainsKey("levels")))
            {
                throw new InvalidDataException($"Expected levels as the only root in {path}.");
            }

            // 展开本文件的别名，避免合并后不同文件使用同名锚点时互相影响。
            var expanded = (YamlMappingNode)CopyNode(document, new HashSet<YamlNode>(ReferenceEqualityComparer.Instance), 0);
            var merged = new YamlMappingNode();
            var includeKey = new YamlScalarNode(IncludeKey);
            if (expanded.Children.TryGetValue(includeKey, out var includes))
            {
                if (includes is not YamlSequenceNode sequence)
                {
                    throw new InvalidDataException($"include must be a list of file names: {path}.");
                }

                var names = new HashSet<string>(loading.Comparer);
                foreach (var item in sequence.Children)
                {
                    if (item is not YamlScalarNode scalar || !IsIncludeName(scalar.Value) || !names.Add(scalar.Value!))
                    {
                        throw new InvalidDataException($"Invalid or repeated include name in {path}.");
                    }

                    var included = Path.Combine(Path.GetDirectoryName(path)!, scalar.Value + ".yaml");
                    Merge(merged, Load(included, loading), path);
                }

                expanded.Children.Remove(includeKey);
            }

            Merge(merged, expanded, path);
            return merged;
        }
        catch (YamlException error)
        {
            throw new InvalidDataException($"Invalid YAML configuration: {path}.", error);
        }
        finally
        {
            loading.Remove(path);
        }
    }

    private static bool IsIncludeName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name) &&
            name is not "." and not ".." &&
            !Path.HasExtension(name) &&
            !name.Contains('/') &&
            !name.Contains('\\') &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static void Merge(YamlMappingNode target, YamlMappingNode source, string path)
    {
        foreach (var pair in source.Children)
        {
            if (pair.Key is not YamlScalarNode key || string.IsNullOrWhiteSpace(key.Value))
            {
                throw new InvalidDataException($"Configuration keys must be nonempty strings: {path}.");
            }

            if (target.Children.ContainsKey(key))
            {
                throw new InvalidDataException($"Duplicate top-level configuration key '{key.Value}' in {path}.");
            }

            target.Add(key, pair.Value);
        }
    }

    private static YamlNode CopyNode(YamlNode node, HashSet<YamlNode> visiting, int depth)
    {
        if (depth > MaximumNodeDepth || !visiting.Add(node))
        {
            throw new InvalidDataException($"Configuration aliases must be acyclic and nesting must be at most {MaximumNodeDepth} levels.");
        }

        try
        {
            if (node is YamlScalarNode scalar)
            {
                return new YamlScalarNode(scalar.Value) { Style = scalar.Style, Tag = scalar.Tag };
            }

            if (node is YamlSequenceNode sequence)
            {
                var result = new YamlSequenceNode();
                foreach (var child in sequence.Children)
                {
                    result.Add(CopyNode(child, visiting, depth + 1));
                }

                return result;
            }

            if (node is YamlMappingNode mapping)
            {
                var result = new YamlMappingNode();
                foreach (var pair in mapping.Children)
                {
                    result.Add(CopyNode(pair.Key, visiting, depth + 1), CopyNode(pair.Value, visiting, depth + 1));
                }

                return result;
            }

            throw new InvalidDataException("Unsupported YAML configuration node.");
        }
        finally
        {
            visiting.Remove(node);
        }
    }

    private static string Serialize(YamlNode node)
    {
        using var output = new StringWriter();
        var stream = new YamlStream(new YamlDocument(node));
        stream.Save(output, assignAnchors: false);
        return output.ToString();
    }

    public static string SelectedPath()
    {
        var path = System.Environment.GetEnvironmentVariable(EngineEnvironment.Config);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"Select a server configuration with {EngineEnvironment.Config}.");
        }

        return path;
    }

    public static ServerConfiguration LoadSelected() => Load(SelectedPath());

    public static ServerConfiguration Load(string path) => new(path);

    public void ValidateProfileStorage()
    {
        if (Mongo is null || Redis is null || string.IsNullOrWhiteSpace(Mongo.PasswordVariables.Profile))
        {
            throw new InvalidDataException("Incomplete Profile storage configuration.");
        }

        Mongo.Validate();
        Redis.Validate();
    }

    private static IReadOnlyDictionary<ProcessType, IReadOnlyList<ProcessType>> ValidateTargets(
        IReadOnlyDictionary<ProcessType, ProcessType[]> configured)
    {
        var types = Enum.GetValues<ProcessType>();
        if (configured.Count != types.Length || types.Any(type => !configured.ContainsKey(type)))
        {
            throw new InvalidDataException("Specify outgoing connections for every process type.");
        }

        var validated = new Dictionary<ProcessType, IReadOnlyList<ProcessType>>();
        foreach (var (type, peers) in configured)
        {
            if (peers.Any(peer => !Enum.IsDefined(peer) || peer == type || peer == ProcessType.GateSvr) ||
                peers.Distinct().Count() != peers.Length)
            {
                throw new InvalidDataException($"Invalid or repeated connection target for {type}.");
            }

            validated.Add(type, Array.AsReadOnly(peers.ToArray()));
        }

        ValidateAcyclic(validated);
        return new ReadOnlyDictionary<ProcessType, IReadOnlyList<ProcessType>>(validated);
    }

    private static void ValidateAcyclic(IReadOnlyDictionary<ProcessType, IReadOnlyList<ProcessType>> targets)
    {
        // 地址发布前要等主动依赖就绪，依赖环会使各进程一直互相等待。
        var visited = new HashSet<ProcessType>();
        var visiting = new HashSet<ProcessType>();
        foreach (var type in Enum.GetValues<ProcessType>())
        {
            Visit(type);
        }

        void Visit(ProcessType type)
        {
            if (visited.Contains(type))
            {
                return;
            }

            if (!visiting.Add(type))
            {
                throw new InvalidDataException($"Cyclic connection dependency involving {type}.");
            }

            foreach (var peer in targets[type])
            {
                Visit(peer);
            }

            visiting.Remove(type);
            visited.Add(type);
        }
    }

    public IReadOnlyDictionary<ProcessType, IReadOnlyList<ProcessType>> DialTargets => targets;

    public IReadOnlyList<ProcessType> GetDialTargets(ProcessType type) => targets[type];

    public bool Dials(ProcessType source, ProcessType target) => GetDialTargets(source).Contains(target);

    public bool ArePeers(ProcessType first, ProcessType second) => Dials(first, second) || Dials(second, first);

    private static Dictionary<ProcessType, ProcessType[]> ParseTargets(IReadOnlyDictionary<string, string[]> configured)
    {
        if (configured is null)
        {
            throw new InvalidDataException("Missing connections configuration.");
        }

        var result = new Dictionary<ProcessType, ProcessType[]>();
        foreach (var pair in configured)
        {
            if (pair.Value is null)
            {
                throw new InvalidDataException($"Invalid connection targets for {pair.Key}.");
            }

            var type = ServerProcess.ParseType(pair.Key);
            result.Add(type, pair.Value.Select(ServerProcess.ParseType).ToArray());
        }

        return result;
    }

    // 只用于一次性严格绑定 YAML，加载完成后仅保留经过校验的配置值与原始映射。
    private sealed class SceneDocument
    {
        public YardDocument? Yard { get; init; }
        public DungeonAccess Access { get; init; }
        public string Kind { get; init; } = "";
        public string Host { get; init; } = "";
        public GridCell? TravelPoint { get; init; }
        public GridCell[] BlockedCells { get; init; } = Array.Empty<GridCell>();
        public Dictionary<string, ResourceArea> ResourceAreas { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, ResourceTemplate> ResourceTemplates { get; init; } = new(StringComparer.Ordinal);
        public SceneSpawn[] Spawns { get; init; } = Array.Empty<SceneSpawn>();
    }

    private sealed class ConfigurationDocument
    {
        public ConfigurationDocument()
        {
        }

        public string Environment { get; init; } = "";
        public string RunDirectory { get; init; } = "";

        public ServerLogLevel LoggingMinimumLevel { get; init; } = ServerLogLevel.Info;
        public int LogicThreadQueueCapacity { get; init; } = DefaultLogicThreadQueueCapacity;
        public EntityStorageOptions? EntityStorage { get; init; }
        public EntitySaveOptions? EntitySave { get; init; }

        public Dictionary<string, int> Processes { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, SceneDocument?> Scenes { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<int, LevelDefinition>? Levels { get; init; }
        public SceneSpaceOptions SceneSpace { get; init; } = new();
        public Dictionary<string, EncounterDocument> Encounters { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, MonsterTemplate> MonsterTemplates { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, StoryDocument> Stories { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, QuestDocument> Quests { get; init; } = new(StringComparer.Ordinal);
        public string? MainScene { get; init; }
        public string? DefaultDungeon { get; init; }
        public Dictionary<string, Dictionary<string, HarvestPeriodOptions>> Activities { get; init; } = new();
        public WelcomeMailOptions? WelcomeMail { get; init; }
        public string? MarketCurrency { get; init; }
        public FarmDocument? Farm { get; init; }
        public DockDocument? Dock { get; init; }
        public int MarketRecoverySeconds { get; init; } = 10;
        public Dictionary<string, string> Items { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> Connections { get; init; } = new(StringComparer.Ordinal);
        public MongoStorageSettings? Mongo { get; init; }
        public RedisStorageSettings? Redis { get; init; }

        public ZooKeeperOptions ZooKeeperOptions { get; init; } = new()
        {
            SessionTimeoutMilliseconds = 0,
            ConnectTimeoutMilliseconds = 0
        };

    }
}
