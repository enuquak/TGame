using YamlDotNet.Serialization;
using TGame;
using TGame.Server.Engine;

internal static class ServerConfigurationChecks
{
    public static void Run(TestServices services)
    {
        var path = Path.GetTempFileName();
        var defaults = Path.Combine(AppContext.BaseDirectory, "config", ServerConfiguration.FileName);
        var baseline = ServerConfiguration.Load(defaults);
        var period = baseline.Activities.Single();
        if (period.Contains(period.Start - 1) || !period.Contains(period.Start) || period.Contains(period.End))
        {
            throw new Exception("活动时间必须使用左闭右开的 UTC 区间。");
        }
        var document = ConfigurationFixture.CreateDocument();
        var baselineTargets = Enum.GetValues<ProcessType>().ToDictionary(type => type.ToString(),
            type => baseline.GetDialTargets(type).Select(target => target.ToString()).ToArray());
        void WriteConnections(IReadOnlyDictionary<string, string[]> configured)
        {
            document[ServerConfiguration.SectionName] = configured;
            File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));
        }

        try
        {
            WriteConnections(new Dictionary<string, string[]>());
            Expect<InvalidDataException>(() => ServerConfiguration.Load(path));
            WriteConnections(baselineTargets);
            var configuration = ServerConfiguration.Load(path);
            Check(configuration.Levels.Count == 1 && configuration.Levels[1].BaseAttack == configuration.SceneSpace.AttackDamage,
                "Legacy configuration lost its attack damage.");
            var original = File.ReadAllText(path);
            foreach (var rows in new[] { "{}", "null", "{2: {baseAttack: 4, requiredExperience: 0}}",
                "{1: {baseAttack: 0, requiredExperience: 0}}", "{1: {baseAttack: 4}}",
                "{1: {baseAttack: 4, requiredExperience: 2}}",
                "{1: {baseAttack: 4, requiredExperience: 0}, 2: {baseAttack: 5, requiredExperience: 0}}" })
            {
                File.WriteAllText(path, original + "\nlevels: " + rows);
                Expect<InvalidDataException>(() => ServerConfiguration.Load(path));
            }
            Check(baseline.Levels.Count > 1 && baseline.Levels[baseline.Levels.Count].RequiredExperience == 0,
                "Expected the shipped level table.");

            File.WriteAllText(path, "{}");
            Check(configuration.GetDialTargets(ProcessType.BaseSvr).SequenceEqual(new[] { ProcessType.RouterSvr, ProcessType.DBMgrSvr }),
                "BaseSvr must retain RouterSvr and DBMgrSvr type dependencies after its file changes.");
            Check(configuration.GetDialTargets(ProcessType.RouterSvr).Count == 0, "RouterSvr must not wait for incoming types.");
            var node = services.CreateNode(new ServerProcess(ProcessType.RouterSvr, 999), configuration);
            Check(node.FirstLinks.IsCompletedSuccessfully, "Valid identities must not be bounded by configured counts.");
            var independent = ServerConfiguration.Load(defaults);
            Check(!ReferenceEquals(configuration, independent), "Independent configurations share an instance.");

            var invalid = new Dictionary<string, string[]>(baselineTargets);
            invalid[nameof(ProcessType.RouterSvr)] = [nameof(ProcessType.BaseSvr)];
            WriteConnections(invalid);
            Expect<InvalidDataException>(() => ServerConfiguration.Load(path));
            invalid[nameof(ProcessType.RouterSvr)] = [nameof(ProcessType.RouterSvr)];
            WriteConnections(invalid);
            Expect<InvalidDataException>(() => ServerConfiguration.Load(path));
            invalid[nameof(ProcessType.RouterSvr)] = [nameof(ProcessType.GateSvr)];
            WriteConnections(invalid);
            Expect<InvalidDataException>(() => ServerConfiguration.Load(path));

            var cycle = Enum.GetValues<ProcessType>().ToDictionary(type => type, _ => Array.Empty<ProcessType>());
            cycle[ProcessType.LoginSvr] = [ProcessType.BaseSvr];
            cycle[ProcessType.BaseSvr] = [ProcessType.SceneSvr];
            cycle[ProcessType.SceneSvr] = [ProcessType.LoginSvr];
            WriteConnections(cycle.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value.Select(type => type.ToString()).ToArray()));
            Expect<InvalidDataException>(() => ServerConfiguration.Load(path));

            foreach (var name in new[] { "Router1", "RouterSvr", "RouterSvr0", "RouterSvr01", "routerSvr1", "Unknown1", "1", "RouterSvr2147483648", "RouterSvr-1" })
            {
                Check(!ServerProcess.TryParse(name, out _), $"Invalid instance was accepted: {name}");
            }

            Check(ServerProcess.Parse("RouterSvr123").ChannelId == 123, "Number parsing failed.");
            Expect<InvalidDataException>(() => ServerProcess.ParseType("Router"));
            Expect<InvalidDataException>(() => ServerProcess.ParseType("RouterSvr1"));
            Expect<InvalidDataException>(() => ServerProcess.ParseType("0"));
            var isolatedTargets = Enum.GetValues<ProcessType>().ToDictionary(type => type.ToString(), _ => Array.Empty<string>());
            WriteConnections(isolatedTargets);
            var isolated = ServerConfiguration.Load(path);
            var next = ServerConfiguration.Load(defaults);
            Check(!isolated.Dials(ProcessType.SceneSvr, ProcessType.RouterSvr) && next.Dials(ProcessType.SceneSvr, ProcessType.RouterSvr),
                "Loading another configuration changed an existing snapshot.");
        }
        finally
        {
            File.Delete(path);
        }

        Console.WriteLine("PASS type topology validation, canonical identities, immutable configuration and independent snapshots.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new Exception($"Expected {typeof(T).Name}.");
    }
}
