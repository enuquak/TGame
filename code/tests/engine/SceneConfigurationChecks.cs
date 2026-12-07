using TGame;
using YamlDotNet.Serialization;

internal static class SceneConfigurationChecks
{
    public static void Run()
    {
        var defaults = new ServerConfiguration(Path.Combine(AppContext.BaseDirectory, "config", ServerConfiguration.FileName));
        var firstHost = ServerProcess.FormatName(nameof(ProcessType.SceneSvr), 1);
        if (defaults.Scenes.Count != 3 ||
            defaults.MainScene is not { Name: "MainWorld", Kind: SceneKind.World, Mine: null } ||
            defaults.DefaultDungeon is not { Name: "FirstDungeon", Access: DungeonAccess.Private, Mine: not null, Yard: null } ||
            defaults.FarmYard is not { Name: "RiverYard", Access: DungeonAccess.Private, Yard: not null, Mine: null } ||
            defaults.Farm?.Scene != defaults.MainScene.Name ||
            defaults.Scenes.Values.Any(scene => scene.Host != firstHost))
        {
            throw new Exception("正式配置应在首个场景服分别开放河湾主世界、默认暗泉副本和个人小院。");
        }
        int residents = defaults.MainScene.Spawns.Count;
        if (defaults.SceneSpace.WorldPartitions is not { } partitions ||
            partitions.MergeResidents != residents ||
            partitions.SplitResidents != residents + 1)
        {
            throw new Exception("默认世界应在首位玩家进入后分块，在只剩常驻实体时合块。");
        }

        var path = Path.GetTempFileName();
        try
        {
            var core = new SerializerBuilder().Build().Serialize(ConfigurationFixture.CreateDocument());
            ServerConfiguration Parse(string yaml)
            {
                File.WriteAllText(path, core + "\n" + yaml);
                return new ServerConfiguration(path);
            }

            var legacy = Parse("");
            if (legacy.Scenes.Count != 0 || legacy.MainScene is not null)
            {
                throw new Exception("Legacy configuration unexpectedly created a scene.");
            }

            const string scenes = """
                scenes:
                  起始城: {kind: World, host: SceneSvr1}
                  Ice-cave: {kind: Dungeon, host: SceneSvr2}
                """;
            var split = Parse(scenes + "\nmainScene: 起始城");
            if (split.MainScene != new SceneDefinition("起始城", SceneKind.World, firstHost) ||
                !ReferenceEquals(split.MainScene, split.Scenes["起始城"]) ||
                split.Scenes["Ice-cave"] != new SceneDefinition("Ice-cave", SceneKind.Dungeon, "SceneSvr2"))
            {
                throw new Exception("Custom scene names, kinds or host assignments changed during parsing.");
            }

            const string several = scenes + "\n  Other: {kind: Dungeon, host: SceneSvr1}\nmainScene: 起始城";
            if (legacy.DefaultDungeon is not null ||
                split.DefaultDungeon != split.Scenes["Ice-cave"] ||
                Parse(several).DefaultDungeon is not null ||
                Parse(several + "\ndefaultDungeon: Other").DefaultDungeon?.Name != "Other")
            {
                throw new Exception("默认副本必须支持旧配置、唯一副本和显式选择。");
            }

            void Reject(string yaml)
            {
                try
                {
                    Parse(yaml);
                }
                catch (InvalidDataException)
                {
                    return;
                }

                throw new Exception($"Expected invalid scene configuration: {yaml}");
            }

            Reject(several + "\ndefaultDungeon: 起始城");
            Reject(several + "\ndefaultDungeon: Missing");
            Reject(scenes);
            Reject(scenes + "\nmainScene: 未配置");
            Reject(scenes + "\nmainScene: Ice-cave");
            Reject("mainScene: Missing");
            const string policy = "sceneSpace: {worldPartitions: {cellSize: 4, sampleMilliseconds: 100, splitResidents: 6, mergeResidents: 5, hotSamples: 2, coldSamples: 2, cooldownSamples: 0, maxBlocks: 2}}";
            Reject(policy.Replace("maxBlocks: 2", "maxBlocks: 0"));
            Reject(policy.Replace("mergeResidents: 5", "mergeResidents: 6"));
            Reject(policy.Replace("cellSize: 4", "cellSize: 0"));
            Reject(policy.Replace("cooldownSamples: 0, ", ""));
            // 双引号 YAML 标量中的转义在解析后成为内部控制字符。
            foreach (var name in new[] { "", " ", " Home", "Home ", @"Ho\tme" })
            {
                Reject($"mainScene: \"{name}\"\nscenes:\n  \"{name}\": {{kind: World, host: SceneSvr1}}");
            }

            foreach (var entry in new[] { "{host: SceneSvr1}", "{kind: World}", "{kind: World, host: SceneSvr1, extra: 1}",
                "{kind: 0, host: SceneSvr1}", "{kind: world, host: SceneSvr1}", "{kind: Other, host: SceneSvr1}",
                "{kind: Dungeon, host: BaseSvr1}", "{kind: Dungeon, host: SceneSvr}", "{kind: Dungeon, host: SceneSvr0}",
                "{kind: Dungeon, host: SceneSvr01}" })
            {
                Reject(scenes + $"\n  Added: {entry}\nmainScene: 起始城");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
