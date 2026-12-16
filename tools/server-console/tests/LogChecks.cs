using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TGame;
using TGame.ServerConsole;

internal static class LogChecks
{
    private const int ChildExitTimeoutMilliseconds = 3000;
    private const string ProcessName = "LogCheck";
    private const string TrafficEvent = "TRAFFIC";

    // A private executable waiting on stdin supplies a real image path, PID and creation time.
    public static void Run(string checkout)
    {
        var name = ServerProcess.FormatName(ProcessName, 1);
        var id = Guid.NewGuid().ToString("N");
        var run = Directory.CreateDirectory(Path.Combine(checkout, "build", "log-check", id)).FullName;
        var logs = Directory.CreateDirectory(Path.Combine(run, name)).FullName;
        var exe = Path.Combine(run, ServerRunFiles.ExecutableName);
        File.Copy(Path.Combine(Environment.SystemDirectory, "sort.exe"), exe);
        using var child = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            var identity = Path.Combine(run, name + ".json");
            long ticks = child.StartTime.ToUniversalTime().Ticks;
            var started = child.StartTime;
            var hour = started.Date.AddHours(started.Hour);
            string prefix = Path.Combine(logs, hour.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture));

            var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            string Row(string ev, string detail = "", int? pid = null, string? role = null, long? time = null, string? instance = null) =>
                JsonSerializer.Serialize(new
                {
                    pid = pid ?? child.Id,
                    role = role ?? ProcessName,
                    instance = instance ?? name,
                    time = new DateTimeOffset(time ?? DateTime.UtcNow.Ticks, TimeSpan.Zero),
                    ev,
                    detail
                }, options);
            void SaveIdentity(long start) => File.WriteAllText(identity, JsonSerializer.Serialize(new
            {
                Pid = child.Id,
                StartedUtcTicks = start
            }));
            SaveIdentity(ticks);
            File.WriteAllLines(prefix + ".log", [
                Row(ServerLogEvents.ProcessFailed, time: ticks - 1), Row(ServerLogEvents.ProcessFailed, pid: 1),
                Row(ServerLogEvents.ProcessFailed, role: nameof(ProcessType.RouterSvr)),
                Row(ServerLogEvents.ProcessFailed, instance: "LogCheck2"), Row(ServerLogEvents.Listen)
            ]);
            File.WriteAllText(Path.Combine(logs, $"{child.Id}-{ticks - 1}-2026110712.log"), Row(ServerLogEvents.ProcessFailed) + "\n");
            File.WriteAllText(Path.Combine(logs, "202602300000.log"), Row(ServerLogEvents.ProcessFailed) + "\n");
            File.WriteAllText(Path.Combine(logs, hour.AddHours(-1).ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + ".log"),
                Row(ServerLogEvents.ProcessFailed) + "\n");
            using var item = new ServerInstance(ProcessName);
            item.Open(run, run, run);
            Check(item.Alive && item.LineCount == 1 && item.Status == ServerStatus.Initializing, "listening starts initialization");
            File.AppendAllText(prefix + ".log", Row(ServerLogEvents.LinksReady) + "\n");
            item.Refresh();
            Check(item.LineCount == 2 && item.Status == ServerStatus.Initializing, "links alone cannot finish initialization");
            File.AppendAllText(prefix + ".log", Row(ServerLogEvents.ProcessReady) + "\n{damaged line}\n");
            item.Refresh();
            Check(item.LineCount == 4 && item.Status == ServerStatus.Ready && item.Lines[^1] == "{damaged line}", "process readiness and diagnostic row");

            File.WriteAllLines(prefix + "_999.log", Enumerable.Repeat(Row(TrafficEvent, new string('a', 256)), 1200));
            File.WriteAllText(prefix + "_1000.log", Row(TrafficEvent, "last shard") + "\n");
            item.Refresh();
            Check(item.Status == ServerStatus.Ready, "log backlog cannot revoke process readiness");
            for (int tick = 0; tick < 8; tick++)
            {
                item.Refresh();
            }

            Check(item.LineCount == 1205 && item.Lines.Count == ServerInstance.MaxRetainedLines && item.Status == ServerStatus.Ready, "numeric roll order and bounded history");

            var minuteShard = Path.Combine(logs, hour.AddMinutes(17).ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + ".log");
            File.WriteAllText(minuteShard, Row(TrafficEvent, "size roll") + "\n");
            item.Refresh();
            Check(item.LineCount == 1206 && item.Status == ServerStatus.Ready, "size roll with actual minute");

            File.AppendAllText(prefix + ".log", Row(TrafficEvent, "late old-process record") + "\n");
            item.Refresh();
            Check(item.LineCount == 1207 && item.Lines[^1].Contains("late old-process record", StringComparison.Ordinal),
                "process handover does not skip late writes to an earlier shard");

            var next = Path.Combine(logs, hour.AddHours(1).ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + ".log");
            var ready = Row(TrafficEvent, "中文");
            var bytes = Encoding.UTF8.GetBytes(ready + "\r\n");
            int split = Array.IndexOf(bytes, (byte)0xe4) + 1;
            Check(split > 1, "multibyte fixture");
            using (var writer = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                writer.Write(bytes.AsSpan(0, split));
                writer.Flush();
                item.Refresh();
                Check(item.LineCount == 1207 && item.Status == ServerStatus.Ready, "partial UTF-8 row");
                writer.Write(bytes.AsSpan(split));
            }

            item.Refresh();
            Check(item.Status == ServerStatus.Ready && item.Lines[^1] == ready, "completed row after hour roll");
            var truncated = Row(TrafficEvent);
            File.WriteAllText(next, truncated + "\n");
            item.Refresh();
            Check(item.Status == ServerStatus.Ready && item.Lines[^1] == truncated, "truncated shard preserves readiness");
            File.AppendAllText(next, Row(ServerLogEvents.ProcessFailed) + "\n" + Row(ServerLogEvents.ProcessReady) + "\n");
            item.Refresh();
            Check(item.Alive && item.Status == ServerStatus.Failed, "failure overrides readiness");

            SaveIdentity(ticks + TimeSpan.TicksPerSecond);
            using var reused = new ServerInstance(ProcessName);
            reused.Open(run, run, run);
            Check(!reused.Alive && reused.Status == ServerStatus.Failed, "reused PID");
            SaveIdentity(ticks);
            using var otherPath = new ServerInstance(ProcessName);
            otherPath.Open(run, run, Path.Combine(run, "other"));
            Check(!otherPath.Alive, "unrelated apphost path");

            var interleaved = Directory.CreateDirectory(Path.Combine(run, "interleaved")).FullName;
            var firstFile = Path.Combine(interleaved, hour.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + ".log");
            var secondFile = Path.Combine(interleaved, hour.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + "_001.log");
            var incomplete = Encoding.UTF8.GetBytes("中文半行\n");
            File.WriteAllBytes(firstFile, incomplete[..1]);
            File.WriteAllText(secondFile, "complete newer shard\n");
            var reader = new RollingLog(interleaved, ticks);
            var replay = new List<string>();
            reader.ReadAvailable(replay.Add);
            Check(replay.SequenceEqual(["complete newer shard"]), "a newer shard does not consume another shard's partial UTF-8");
            using (var append = new FileStream(firstFile, FileMode.Append))
            {
                append.Write(incomplete.AsSpan(1));
            }

            reader.ReadAvailable(replay.Add);
            Check(replay.SequenceEqual(["complete newer shard", "中文半行"]), "late UTF-8 completion resumes the correct shard without duplicates");
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(ChildExitTimeoutMilliseconds))
            {
                child.Kill();
                child.WaitForExit();
            }
        }

        Console.WriteLine("PASS rolling logs, partial UTF-8, readiness, replay and PID ownership.");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Log check failed: " + name);
        }
    }
}
