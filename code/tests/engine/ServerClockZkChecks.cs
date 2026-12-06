using System.Diagnostics;
using System.Globalization;
using System.Text;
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
        var offsetPath = root + "/clock-offset-ticks";
        var samplePath = root + "/clock-sample";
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
            int acceptedWrites;
            TimeSpan finalOffset;
            DateTimeOffset first;
            await using (var provider = services.BuildServiceProvider())
            {
                var clock = provider.GetRequiredService<ServerClock>();
                Check(ReferenceEquals(clock, provider.GetRequiredService<TimeProvider>()), "Game time providers must share one clock.");
                var reader = provider.GetRequiredService<ZooKeeperProxy>();
                var source = provider.GetRequiredService<IServerTimeSource>();
                Check(ReferenceEquals(reader, source), "The authoritative time source must reuse the process ZooKeeper session.");
                await reader.InitializeAsync(stop);
                await reader.ClaimProcessAsync(ProcessType.SceneSvr, stop);
                await reader.InitializeServerClockAsync(clock, stop);
                Check(clock.Offset == TimeSpan.Zero, "A new isolation root must start at physical UTC.");
                long physicalMs = await source.ReadServerUnixMsAsync(stop);
                var zeroSample = await inspector.existsAsync(samplePath).WaitAsync(stop);
                Check(physicalMs == zeroSample.getMtime(), "A zero-offset sample must return ZooKeeper UTC.");
                var physicalStart = DateTimeOffset.FromUnixTimeMilliseconds(physicalMs);
                var target = physicalStart.AddDays(2);
                first = physicalStart.AddDays(1).AddTicks(17).ToOffset(TimeSpan.FromHours(8));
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
                var firstWake = clock.DelayUntilAsync(clock.GetUtcNow().AddHours(12), stop);
                var initial = Receipt(await CommandAsync(nameof(ProcessType.GMSvr), "time", "set", first.ToString("O")));
                var gmSample = await inspector.existsAsync(samplePath).WaitAsync(stop);
                Check(gmSample is not null && first - initial.Offset == DateTimeOffset.FromUnixTimeMilliseconds(gmSample.getMtime()),
                    "GM must compute the exact offset from its ZooKeeper sample.");
                var firstCommit = await inspector.existsAsync(offsetPath).WaitAsync(stop);
                Check(initial.Utc == DateTimeOffset.FromUnixTimeMilliseconds(firstCommit.getMtime()) + initial.Offset,
                    "GM set must report UTC at its own offset commit.");
                using var changes = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var watch = reader.WatchServerClockAsync(clock, changes.Token);
                try
                {
                    await firstWake;
                    Check(clock.Offset == initial.Offset, "The startup watch missed a GM write.");
                    var nextWake = clock.DelayUntilAsync(clock.GetUtcNow().AddHours(12), stop);
                    var absolute = target.UtcDateTime.ToString("O");
                    var writes = await Task.WhenAll(CommandAsync(nameof(ProcessType.GMSvr), "time", "set", absolute),
                        CommandAsync(nameof(ProcessType.GMSvr), "time", "set", absolute));
                    var accepted = writes.Where(reply => reply.Code == 0).Select(Receipt).ToArray();
                    Check(accepted.Length > 0 && writes.All(reply => reply.Code == 0 || IsPastRejection(reply)),
                        "A competing GM must either reach the target or reject it as superseded.");
                    acceptedWrites = 1 + accepted.Length;
                    finalOffset = accepted[0].Offset;
                    Check(accepted.All(receipt => receipt.Offset == finalOffset),
                        "Two GMs can accept the same target only with the same millisecond sample.");
                    var committed = await inspector.existsAsync(offsetPath).WaitAsync(stop);
                    var physical = target - finalOffset;
                    Check(physical >= DateTimeOffset.FromUnixTimeMilliseconds(gmSample!.getMtime()) &&
                        physical <= DateTimeOffset.FromUnixTimeMilliseconds(committed.getMtime()),
                        "The winning GM offset must come from a ZooKeeper sample before its commit.");
                    await nextWake;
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
            var reply = await CommandAsync(nameof(ProcessType.GMSvr), "time");
            var query = Receipt(reply);
            var querySample = await inspector.existsAsync(samplePath).WaitAsync(stop);
            Check(query.Offset == finalOffset && query.Utc == DateTimeOffset.FromUnixTimeMilliseconds(querySample.getMtime()) + finalOffset,
                "A fresh GM query must report its own ZooKeeper sample plus the persisted offset.");
            var stat = await inspector.existsAsync(offsetPath).WaitAsync(stop);
            Check(stat.getEphemeralOwner() == 0 && stat.getVersion() == acceptedWrites,
                "Only accepted GM writes may change the persistent offset or trigger its data watch.");
            await CheckLegacySamplesAsync(inspector, options, log, offsetPath, samplePath, stop);
            var maximum = Receipt(await CommandAsync(nameof(ProcessType.GMSvr), "time", "set", DateTimeOffset.MaxValue.ToString("O")));
            var capped = Receipt(await CommandAsync(nameof(ProcessType.GMSvr), "time"));
            Check(maximum.Utc == DateTimeOffset.MaxValue && capped.Utc == maximum.Utc && capped.Offset == maximum.Offset,
                "GM set and query receipts must saturate at the UTC calendar limit.");
            Console.WriteLine($"PASS clock samples, legacy offset, same-millisecond versions, concurrent GM writes, watches and cold restart. GM time {reply.Text}");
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

    private static async Task CheckLegacySamplesAsync(ZooKeeper inspector, ZooKeeperOptions options, GameLog log,
        string offsetPath, string samplePath, CancellationToken stop)
    {
        static byte[] OffsetData(long ticks) => Encoding.UTF8.GetBytes(ticks.ToString(CultureInfo.InvariantCulture));

        // 模拟旧运行组：只有数字偏移。同一事务内的两次调时有不同的版本和相同的 mtime。
        long ticks = 3 * TimeSpan.TicksPerDay + 17;
        await inspector.deleteAsync(samplePath).WaitAsync(stop);
        var changes = await inspector.multiAsync([
            Op.setData(offsetPath, OffsetData(ticks - TimeSpan.TicksPerMillisecond), -1),
            Op.setData(offsetPath, OffsetData(ticks), -1)
        ]).WaitAsync(stop);
        var first = ((OpResult.SetDataResult)changes[0]).getStat();
        var last = ((OpResult.SetDataResult)changes[1]).getStat();
        Check(first.getMtime() == last.getMtime() && first.getVersion() + 1 == last.getVersion(),
            "Expected adjacent scalar versions in the same ZooKeeper millisecond.");

        await using var reader = new ZooKeeperProxy(options, log);
        await reader.InitializeAsync(stop);
        await reader.ClaimProcessAsync(ProcessType.DBMgrSvr, stop);
        var resumed = await reader.ReadServerUnixMsAsync(stop);
        var sample = await inspector.existsAsync(samplePath).WaitAsync(stop);
        var scalar = await inspector.existsAsync(offsetPath).WaitAsync(stop);
        Check(sample.getEphemeralOwner() == 0 && scalar.getMzxid() == last.getMzxid() &&
            resumed == sample.getMtime() + ticks / TimeSpan.TicksPerMillisecond,
            "A cold reader must sample the existing scalar without rewriting it.");

        // 独立会话竞争。用事务 ID 判断采样在线上落在修改的哪一侧，不依赖客户端时序。
        for (int i = 0; i < 4; i++)
        {
            long next = ticks + TimeSpan.TicksPerHour;
            var read = reader.ReadServerUnixMsAsync(stop);
            var write = inspector.setDataAsync(offsetPath, OffsetData(next), scalar.getVersion()).WaitAsync(stop);
            await Task.WhenAll(read, write);
            scalar = await write;
            var stamped = await inspector.existsAsync(samplePath).WaitAsync(stop);
            long expected = stamped.getMzxid() < scalar.getMzxid() ? ticks : next;
            Check(stamped.getVersion() == sample.getVersion() + 1 &&
                await read == stamped.getMtime() + expected / TimeSpan.TicksPerMillisecond,
                "A clock sample must pair its own mtime with the offset at that transaction.");
            sample = stamped;
            ticks = next;
        }

        var invalid = await inspector.setDataAsync(offsetPath, "-1"u8.ToArray(), scalar.getVersion()).WaitAsync(stop);
        try
        {
            await reader.ReadServerUnixMsAsync(stop);
            throw new Exception("An invalid clock scalar produced an economic timestamp.");
        }
        catch (InvalidDataException)
        {
        }
        await inspector.setDataAsync(offsetPath, OffsetData(ticks), invalid.getVersion()).WaitAsync(stop);

        await reader.DisposeAsync();
        try
        {
            await reader.ReadServerUnixMsAsync(stop);
            throw new Exception("A closed ZooKeeper session produced an economic timestamp.");
        }
        catch (IOException)
        {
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
