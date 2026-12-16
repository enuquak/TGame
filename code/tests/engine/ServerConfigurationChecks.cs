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

            File.WriteAllText(path, "{}");
            Check(configuration.GetDialTargets(ProcessType.BaseSvr).SequenceEqual(new[] { ProcessType.RouterSvr, ProcessType.DBMgrSvr }),
                "BaseSvr must retain RouterSvr and DBMgrSvr type dependencies after its file changes.");
            Check(configuration.GetDialTargets(ProcessType.RouterSvr).Count == 0, "RouterSvr must not wait for incoming types.");
            var node = services.CreateNode(new ServerProcess(ProcessType.RouterSvr, 999), configuration);
            Check(node.FirstLinks.IsCompletedSuccessfully, "Valid identities must not be bounded by configured counts.");
            var independent = ServerConfiguration.Load(defaults);
            Check(!ReferenceEquals(configuration, independent), "Independent configurations share an instance.");

            void RejectTargets(ProcessType source, params string[] targets)
            {
                var invalid = new Dictionary<string, string[]>(baselineTargets) { [source.ToString()] = targets };
                WriteConnections(invalid);
                Expect<InvalidDataException>(() => ServerConfiguration.Load(path));
            }

            RejectTargets(ProcessType.RouterSvr, nameof(ProcessType.BaseSvr));
            RejectTargets(ProcessType.RouterSvr, nameof(ProcessType.RouterSvr));
            RejectTargets(ProcessType.RouterSvr, nameof(ProcessType.GateSvr));
            RejectTargets(ProcessType.LoginSvr, nameof(ProcessType.RouterSvr), nameof(ProcessType.RouterSvr));
            RejectTargets(ProcessType.LoginSvr, "Unknown");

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
            Check(!ServerProcess.TryParse("BaseSvr4194304", out _), "A channel must fit in 22 bits.");
            Expect<ArgumentOutOfRangeException>(() => ServerProcess.FormatName(nameof(ProcessType.BaseSvr), 4194304));
            Expect<ArgumentOutOfRangeException>(() => _ = new ServerProcess((ProcessType)1024, 1).ProcessId);
            var million = ServerProcess.Parse(nameof(ProcessType.BaseSvr), "1000000");
            Check(million.ProcessId == (2u << 22 | 1_000_000u), "BaseSvr process ID changed.");
            Check(ServerProcess.Parse("GateSvr4194303").ProcessId == 4194303, "Last valid channel rejected.");
            Check(ServerProcess.Parse("SceneSvr1000000").ProcessId != million.ProcessId, "Different process types collided.");
            foreach (var channel in new[] { "", "01", "0", "-1", "+1", " 1", "4194304" })
            {
                Expect<InvalidDataException>(() => ServerProcess.Parse(nameof(ProcessType.BaseSvr), channel));
            }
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
