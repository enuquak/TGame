using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using org.apache.zookeeper;
using TGame;
using TGame.Server;
using TGame.Server.Engine;
using YamlDotNet.Serialization;

internal static class ServerClockZkChecks
{
    public static async Task RunAsync(ushort port)
    {
        var root = "/time02-" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("tgame-time02-");
        var configPath = Path.Combine(directory.FullName, ServerConfiguration.FileName);
        var document = ConfigurationFixture.CreateDocument();
        var settings = (Dictionary<string, object>)document[ZooKeeperOptions.SectionName];
        settings["endpoint"] = $"127.0.0.1:{port}";
        settings["discoveryRoot"] = root;
        settings["workerRootPath"] = root + "/workers";
        File.WriteAllText(configPath, new SerializerBuilder().Build().Serialize(document));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var stop = deadline.Token;
        var configuration = ServerConfiguration.Load(configPath);
        var options = configuration.ZooKeeperOptions;
        var inspector = new ZooKeeper(options.Endpoint, options.SessionTimeoutMilliseconds, new ZooKeeperSession());
        try
        {
            using var log = new GameLog();
            var services = new ServiceCollection();
            ServerServices.AddProcessServices(services, configuration, log);
            var before = DateTimeOffset.UtcNow;
            var first = before.AddDays(1).ToOffset(TimeSpan.FromHours(8));
            var target = before.AddDays(2);
            TimeSpan finalOffset;
            await using (var provider = services.BuildServiceProvider())
            {
                var clock = provider.GetRequiredService<ServerClock>();
                Check(ReferenceEquals(clock, provider.GetRequiredService<TimeProvider>()), "Game time providers must share one clock.");
                var reader = provider.GetRequiredService<ZooKeeperProxy>();
                await reader.InitializeAsync(stop);
                await reader.ClaimProcessAsync(ProcessType.SceneSvr, stop);
                await reader.InitializeServerClockAsync(clock, stop);
                Check(clock.Offset == TimeSpan.Zero, "A new isolation root must start at physical UTC.");
                foreach (DateTimeOffset? request in new DateTimeOffset?[] { null, first })
                {
                    try
                    {
                        await reader.ManageServerClockAsync(request, stop);
                        throw new Exception("A scene process executed a GM time command.");
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                // 在消费通知之前完成第一次写，覆盖启动快照与后台监听的交界。
                var initial = Receipt(await CommandAsync(nameof(ProcessType.GMSvr), "time", "set", first.ToString("O")));
                Check(initial.Offset >= first - DateTimeOffset.UtcNow && initial.Offset <= first - before,
                    "An explicit UTC offset must identify the requested instant.");
                using var changes = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var watch = reader.WatchServerClockAsync(clock, changes.Token);
                try
                {
                    await clock.DelayUntilAsync(first, stop);
                    Check(clock.Offset == initial.Offset, "The startup watch missed a GM write.");
                    var absolute = target.UtcDateTime.ToString("O");
                    var beforeWrite = DateTimeOffset.UtcNow;
                    var writes = await Task.WhenAll(CommandAsync(nameof(ProcessType.GMSvr), "time", "set", absolute),
                        CommandAsync(nameof(ProcessType.GMSvr), "time", "set", absolute));
                    Check(writes.Count(IsPastRejection) == 1, "Exactly one concurrent GM should reject the superseded target.");
                    finalOffset = Receipt(writes.Single(reply => reply.Code == 0)).Offset;
                    Check(finalOffset >= target - DateTimeOffset.UtcNow && finalOffset <= target - beforeWrite,
                        "The next offset must be measured against physical UTC.");
                    await clock.DelayUntilAsync(target, stop);
                    Check(clock.Offset == finalOffset, "The watch did not rearm for the next write.");
                }
                finally
                {
                    changes.Cancel();
                    try
                    {
                        await watch;
                    }
                    catch (OperationCanceledException) when (changes.IsCancellationRequested)
                    {
                    }
                }
            }

            var past = await CommandAsync(nameof(ProcessType.GMSvr), "time", "set", first.ToString("O"));
            Check(IsPastRejection(past), past.Text);
            var unzoned = await CommandAsync(nameof(ProcessType.GMSvr), "time", "set", "2099-01-01T00:00:00");
            Check(unzoned.Code != 0 && unzoned.Text.Contains("explicit UTC offset", StringComparison.Ordinal), unzoned.Text);
            var coldStart = DateTimeOffset.UtcNow;
            var reply = await CommandAsync(nameof(ProcessType.GMSvr), "time");
            var query = Receipt(reply);
            Check(query.Offset == finalOffset && query.Utc >= coldStart + finalOffset && query.Utc <= DateTimeOffset.UtcNow + finalOffset,
                "A fresh GM process did not resume physical UTC plus the persisted offset.");
            var stat = await inspector.existsAsync(root + "/clock-offset-ticks").WaitAsync(stop);
            Check(stat.getEphemeralOwner() == 0 && stat.getVersion() == 2, "Only the two accepted writes may change the persistent record.");
            Console.WriteLine($"PASS cluster clock startup snapshot, repeated watches, concurrent GM writes and cold restart. GM time {reply.Text}");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (await inspector.existsAsync(root).WaitAsync(cleanup.Token) is not null)
                {
                    await ZKUtil.deleteRecursiveAsync(inspector, root).WaitAsync(cleanup.Token);
                }
            }
            finally
            {
                await inspector.closeAsync();
                directory.Delete(true);
            }
        }

        async Task<(int Code, string Text)> CommandAsync(params string[] arguments)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(ServerServices).Assembly.Location);
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment[EngineEnvironment.Config] = configPath;
            start.Environment[EngineEnvironment.RunDirectory] = directory.FullName;
            start.Environment[EngineEnvironment.LogRoot] = directory.FullName;
            using var child = Process.Start(start) ?? throw new Exception("Could not start GM command.");
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            try
            {
                await child.WaitForExitAsync(stop);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }

            await Task.WhenAll(output, error);
            return (child.ExitCode, child.ExitCode == 0 ? output.Result.Trim() : error.Result.Trim());
        }
    }

    private static bool IsPastRejection((int Code, string Text) reply) =>
        reply.Code != 0 && reply.Text.Contains("Cannot set server time to the past.", StringComparison.Ordinal);

    private static (DateTimeOffset Utc, TimeSpan Offset) Receipt((int Code, string Text) reply)
    {
        Check(reply.Code == 0, reply.Text);
        using var json = JsonDocument.Parse(reply.Text);
        var utc = json.RootElement.GetProperty("utc");
        Check(utc.GetString()!.EndsWith('Z'), "Expected a UTC receipt.");
        return (utc.GetDateTimeOffset(), TimeSpan.FromTicks(json.RootElement.GetProperty("offsetTicks").GetInt64()));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
