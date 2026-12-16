using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TGame;
using TGame.ServerConsole;

internal static class DynamicIdentityChecks
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tgame-identity-" + Guid.NewGuid().ToString("N"))).FullName;
        var executable = Path.Combine(root, ServerRunFiles.ExecutableName);
        File.Copy(Path.Combine(Environment.SystemDirectory, "sort.exe"), executable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        using var child = Process.Start(start)!;
        using var sibling = Process.Start(start)!;
        try
        {
            const string role = nameof(ProcessType.RouterSvr);
            var name = ServerProcess.FormatName(role, 1);
            var siblingName = ServerProcess.FormatName(role, 2);
            long ticks = child.StartTime.ToUniversalTime().Ticks;
            File.WriteAllText(Path.Combine(root, name + ".json"), JsonSerializer.Serialize(new { Pid = child.Id, StartedUtcTicks = ticks }));
            var key = ServerRunFiles.ProcessKey(child.Id, ticks);
            var started = child.StartTime;
            var fileName = started.Date.AddHours(started.Hour).ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + ".log";
            var startupDirectory = Directory.CreateDirectory(ServerRunFiles.StartupLogDirectory(root, child.Id, ticks)).FullName;
            var startupFile = Path.Combine(startupDirectory, fileName);
            var startupFailure = JsonSerializer.Serialize(new
            {
                pid = child.Id,
                role,
                instance = role,
                time = DateTimeOffset.UtcNow,
                ev = ServerLogEvents.ProcessFailed,
                detail = "ZooKeeper connection failed before registration"
            });
            File.WriteAllText(startupFile, startupFailure + "\n");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var failed = new ServerInstance(role);
                failed.Open(root, root, root);
                if (failed.Status != ServerStatus.Failed || !failed.Lines.Contains(startupFailure))
                {
                    throw new Exception("Console must show startup failures before registration and after reopening.");
                }
            }

            File.Delete(startupFile);

            var siblingKey = ServerRunFiles.ProcessKey(sibling.Id, sibling.StartTime.ToUniversalTime().Ticks);
            ServerRunFiles.WriteInstanceName(root, key, name);

            // PID、启动时间和路径都匹配，但记录指向了另一个实例。
            File.Copy(Path.Combine(root, name + ".json"), Path.Combine(root, siblingName + ".json"));
            using (var wrong = new ServerInstance(role, 2))
            {
                wrong.Open(root, root, root);
                if (wrong.Alive || wrong.Pid != null)
                {
                    throw new Exception("A stale record attached the first process to the second tab.");
                }
            }

            File.Delete(Path.Combine(root, siblingName + ".json"));
            // 模拟控制台启动第二个实例后，还没保存 PID 就被关闭。
            File.WriteAllText(Path.Combine(root, "starting-" + siblingName), "");
            var writeName = Task.Run(async () =>
            {
                await Task.Delay(150);
                ServerRunFiles.WriteInstanceName(root, siblingKey, siblingName);
            });
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var recovered = new ServerInstance(role, 2);
                recovered.Open(root, root, root);
                if (!recovered.Alive || recovered.Pid != sibling.Id || recovered.Name != siblingName)
                {
                    throw new Exception("Failed to recover the second instance sharing the same executable.");
                }
            }

            await writeName;
            var logs = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var ready = JsonSerializer.Serialize(new { pid = child.Id, role, instance = name, ev = ServerLogEvents.ProcessReady });
            File.WriteAllText(Path.Combine(logs, fileName), ready + "\n");
            using var instance = new ServerInstance(role);
            instance.Open(root, root, root);
            if (!instance.Alive ||
                instance.Pid != child.Id ||
                instance.Name != name ||
                instance.Status != ServerStatus.Ready)
            {
                throw new Exception("Console must restore the first instance and its own logs.");
            }

            var stopping = instance.StopAsync(Console.WriteLine);
            var marker = ServerRunFiles.StopProcessPrefix + key;
            if (!File.Exists(Path.Combine(root, marker)) ||
                File.Exists(Path.Combine(root, ServerRunFiles.StopProcessPrefix + siblingKey)))
            {
                throw new Exception("Stop must address the exact process lifetime, not a reusable instance number.");
            }

            child.StandardInput.Close();
            await stopping;
            if (sibling.HasExited)
            {
                throw new Exception("Stopping the first instance stopped the second one.");
            }

            File.Delete(Path.Combine(root, marker));
            foreach (var signal in new[] { ServerRunFiles.StopGroup, ServerRunFiles.StopRolePrefix + name })
            {
                var path = Path.Combine(root, signal);
                File.WriteAllText(path, "");
                instance.Refresh();
                if (instance.Status != ServerStatus.Stopped)
                {
                    throw new Exception($"Manual stop marker {signal} was reported as an unexpected exit.");
                }

                File.Delete(path);
            }

            Console.WriteLine("PASS console identity, logs and stop protocol.");
        }
        finally
        {
            foreach (var process in new[] { child, sibling })
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
        }
    }
}
