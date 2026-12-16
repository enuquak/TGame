using System.Reflection;
using YamlDotNet.Serialization;
using TGame;
using TGame.ServerConsole;

internal static class GroupConfigChecks
{
    public static void Run(string checkout)
    {
        var original = Environment.GetEnvironmentVariable(EngineEnvironment.Config);
        try
        {
            CheckSelectedConfiguration(checkout);
            CheckCountUpdate(checkout);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EngineEnvironment.Config, original);
        }

        Console.WriteLine("PASS selected YAML, direct configuration paths, runtime directories and startup counts.");
    }

    private static void CheckSelectedConfiguration(string checkout)
    {
        var root = Path.Combine(checkout, "build", "group-config-check", Guid.NewGuid().ToString("N"));
        var configDirectory = Directory.CreateDirectory(Path.Combine(root, "code/server/config")).FullName;
        var consoleDirectory = Directory.CreateDirectory(Path.Combine(root, "tools/server-console")).FullName;
        File.WriteAllText(Path.Combine(consoleDirectory, "project.json"),
            """{"environmentName":"配置检查","commands":["Start"]}""");
        var counts = Enum.GetValues<ProcessType>().ToDictionary(type => type.ToString(), _ => 1);
        var defaultConfiguration = Path.Combine(configDirectory, ServerConfiguration.FileName);
        WriteConfiguration(defaultConfiguration, counts);
        Environment.SetEnvironmentVariable(EngineEnvironment.Config, null);
        using (var defaults = new ConsoleSession(root))
        {
            if (defaults.Instances.Count != counts.Count)
            {
                throw new Exception("The console did not use the repository YAML entry point.");
            }
        }

        counts[nameof(ProcessType.LoginSvr)] = 2;
        counts[nameof(ProcessType.BaseSvr)] = 3;
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(root, "selected")).FullName;
        var selected = Path.Combine(selectedDirectory, ServerConfiguration.FileName);
        WriteConfiguration(selected, counts);
        Environment.SetEnvironmentVariable(EngineEnvironment.Config, Path.GetRelativePath(root, selected));
        using var session = new ConsoleSession(root);
        if (session.Instances.Count != 11 ||
            session.Instances.Select(item => item.Name).Distinct().Count() != 11 ||
            session.Instances.Count(item => item.Role == nameof(ProcessType.LoginSvr)) != 2 ||
            session.Instances.Count(item => item.Role == nameof(ProcessType.BaseSvr)) != 3)
        {
            throw new Exception("The console did not expand the selected YAML instance counts.");
        }

        var sessionName = Guid.NewGuid().ToString("N");
        var sessions = Path.Combine(root, "logs/tools/server-console");
        var run = Directory.CreateDirectory(Path.Combine(sessions, sessionName)).FullName;
        File.WriteAllText(Path.Combine(run, ConsoleSession.SessionMarker), "");
        File.WriteAllText(Path.Combine(run, ServerRunFiles.SharedExecutableMarker), "");
        File.WriteAllText(Path.Combine(sessions, "current"), sessionName);

        var build = Directory.CreateDirectory(Path.Combine(root, "build-output")).FullName;
        Directory.CreateDirectory(Path.Combine(build, "config"));
        File.WriteAllText(Path.Combine(build, "TGame.Server.exe"), "apphost");
        File.WriteAllText(Path.Combine(build, "config", ServerConfiguration.FileName), "stale: build output");
        var snapshot = Path.Combine(root, "build", "server-console", "runs", sessionName);
        ConsoleSession.PrepareSnapshot(build, snapshot);
        if (Directory.Exists(Path.Combine(snapshot, "config")) || File.Exists(Path.Combine(run, ServerConfiguration.FileName)))
        {
            throw new Exception("Executable copies must not save configuration snapshots.");
        }

        var executable = Path.Combine(snapshot, "TGame.Server.exe");
        if (Directory.GetFiles(snapshot, "*.exe").Length != 1 || File.ReadAllText(executable) != "apphost")
        {
            throw new Exception("All instances must share a single TGame.Server.exe in this run.");
        }

        using var restored = new ConsoleSession(root);
        if (restored.Instances.Count != 11)
        {
            throw new Exception("Reopening the console did not read the selected configuration.");
        }

        var startInfo = typeof(ConsoleSession).GetMethod("StartInfo", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var instance in restored.Instances)
        {
            var start = (System.Diagnostics.ProcessStartInfo)startInfo.Invoke(restored, [instance, sessionName])!;
            if (start.FileName != executable ||
                start.ArgumentList.Count != 2 ||
                start.ArgumentList[0] != instance.Role ||
                start.ArgumentList[1] != instance.ChannelId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                start.Environment[EngineEnvironment.Config] != selected ||
                start.Environment[EngineEnvironment.RunDirectory] != run)
            {
                throw new Exception($"Unexpected executable, arguments or environment for {instance.Name}.");
            }
        }

        if (!File.ReadAllText(selected).Contains("include: [ops, process]") ||
            new ServerConfiguration(selected).RunDirectory != "logs/server-runs")
        {
            throw new Exception("Starting a run changed the source configuration.");
        }

        var validEntry = File.ReadAllText(defaultConfiguration).Replace("include: [ops, process]", "include: [ops]");
        validEntry += "\nconnections:\n" + string.Join("\n", Enum.GetValues<ProcessType>().Select(type => $"  {type}: []"));
        var validCounts = "processes:\n" + string.Join("\n", counts.Select(pair => $"  {pair.Key}: {pair.Value}"));
        File.WriteAllText(defaultConfiguration, validEntry + "\n" + validCounts);
        _ = ServerGroup.Load(defaultConfiguration);
        (string Yaml, string Reason)[] invalid =
        [
            ("processes: [bad", "Invalid YAML configuration"),
            (validCounts.Replace("RouterSvr: 1", "RouterSvr: -1"), "Invalid or missing process count for RouterSvr"),
            (validCounts.Replace("RouterSvr: 1", "RouterSvr: 1.5"), "Invalid configuration"),
            (validCounts.Replace("RouterSvr: 1", "Unknown: 1"), "Unknown process type Unknown"),
            (validCounts.Replace("RouterSvr: 1", "RouterSvr: 1\n  RouterSvr: 2"), "Invalid YAML configuration"),
            (validCounts.Replace("  RouterSvr: 1\n", ""), "count of every process type"),
            ("processes:\n" + string.Join("\n", counts.Select(pair => $"  {pair.Key}: 0")), "at least one process")
        ];
        foreach (var (yaml, reason) in invalid)
        {
            File.WriteAllText(defaultConfiguration, validEntry + "\n" + yaml);
            try
            {
                ServerGroup.Load(defaultConfiguration);
                throw new Exception("Accepted invalid counts, unknown types or duplicate configuration keys.");
            }
            catch (InvalidDataException error) when (error.Message.Contains(reason, StringComparison.Ordinal))
            {
            }
        }

        File.Delete(Path.Combine(run, ServerRunFiles.SharedExecutableMarker));
        try
        {
            using var unsupported = new ConsoleSession(root);
            throw new Exception("Accepted a run without the current identity format marker.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void CheckCountUpdate(string checkout)
    {
        var directory = Directory.CreateDirectory(Path.Combine(checkout, "count-update")).FullName;
        var path = Path.Combine(directory, ServerConfiguration.FileName);
        var counts = Enum.GetValues<ProcessType>().ToDictionary(type => type.ToString(), _ => 1);
        WriteConfiguration(path, counts);
        File.Move(Path.Combine(directory, "process.yaml"), Path.Combine(directory, "topology.yaml"));
        File.WriteAllText(path, File.ReadAllText(path).Replace("[ops, process]", "[ops, topology]"));
        counts[nameof(ProcessType.LoginSvr)] = 2;
        UpdateCounts(path, counts);
        if (new ServerConfiguration(path).Group.GetStartupMinimum(ProcessType.LoginSvr) != 2)
        {
            throw new Exception("Count updates must follow the selected include file.");
        }

        File.WriteAllText(path, File.ReadAllText(path).Replace("include: [ops, topology]", "") + "\n" +
            File.ReadAllText(Path.Combine(directory, "ops.yaml")) + "\n" + File.ReadAllText(Path.Combine(directory, "topology.yaml")));
        counts[nameof(ProcessType.LoginSvr)] = 3;
        UpdateCounts(path, counts);
        var updated = new ServerConfiguration(path);
        if (updated.Group.GetStartupMinimum(ProcessType.LoginSvr) != 3 || updated.Mongo!.DatabaseName != "snapshot-check")
        {
            throw new Exception("Count updates must support a single-file configuration and preserve other settings.");
        }
    }

    internal static void UpdateCounts(string configuration, IReadOnlyDictionary<string, int> counts)
    {
        // 校验仍由产品加载器负责；测试只定位并修改临时输入中声明数量的文件。
        _ = new ServerConfiguration(configuration);
        if (!UpdateFile(configuration))
        {
            throw new InvalidDataException("The test configuration has no process counts.");
        }

        bool UpdateFile(string path)
        {
            var document = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            if (document.ContainsKey(ServerGroup.SectionName))
            {
                document[ServerGroup.SectionName] = counts;
                File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));
                return true;
            }

            if (document.TryGetValue(ServerConfiguration.IncludeKey, out var includes))
            {
                foreach (var include in (IEnumerable<object>)includes)
                {
                    if (UpdateFile(Path.Combine(Path.GetDirectoryName(path)!, include + ".yaml")))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    private static void WriteConfiguration(string path, IReadOnlyDictionary<string, int> counts)
    {
        var directory = Path.GetDirectoryName(path)!;
        File.WriteAllText(path, """
            include: [ops, process]
            environment: snapshot-check
            loggingMinimumLevel: DEBUG
            runDirectory: logs/server-runs
            """);
        File.WriteAllText(Path.Combine(directory, "ops.yaml"), """
            mongo:
              endpoint: snapshot-host:27017
              databaseName: &database snapshot-check
              authenticationDatabase: *database
              userName: snapshot-user
              serverSelectionTimeoutSeconds: 5
            zooKeeperOptions:
              endpoint: 127.0.0.1:2181
              discoveryRoot: /snapshot-check
              sessionTimeoutMilliseconds: 10000
              connectTimeoutMilliseconds: 10000
            """);
        var connections = Enum.GetValues<ProcessType>().Select(type =>
            $"  {type}: [{(type == ProcessType.BaseSvr ? nameof(ProcessType.RouterSvr) : "")}]");
        File.WriteAllText(Path.Combine(directory, "process.yaml"),
            "processes:\n" + string.Join("\n", counts.Select(pair => $"  {pair.Key}: {pair.Value}")) +
            "\nconnections:\n" + string.Join("\n", connections) + "\n");
    }
}
