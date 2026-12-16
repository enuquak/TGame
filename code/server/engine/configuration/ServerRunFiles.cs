using System;
using System.Diagnostics;
using System.IO;

namespace TGame;

public static class ServerRunFiles
{
    public const string ExecutableName = "TGame.Server.exe";
    public const string StopGroup = "stop";
    public const string StopRolePrefix = "stop-";
    public const string StopProcessPrefix = "stop-process-";
    public const string IdentityPrefix = "instance-";
    public const string SharedExecutableMarker = "shared-executable";

    public static string ProcessKey(int pid, long startedUtcTicks) =>
        FormattableString.Invariant($"{pid}-{startedUtcTicks}");

    public static void WriteInstanceName(string runDirectory, string processKey, string instanceName)
    {
        var path = Path.Combine(runDirectory, IdentityPrefix + processKey);
        File.WriteAllText(path + ".tmp", instanceName);
        File.Move(path + ".tmp", path, true);
    }

    public static string? ReadInstanceName(string runDirectory, string processKey)
    {
        var path = Path.Combine(runDirectory, IdentityPrefix + processKey);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    // 连续启动或控制台中断后立即重开时，宿主可能还没写出本地实例名。
    public static string? WaitForInstanceName(string runDirectory, Process child)
    {
        const int pollMilliseconds = 20;
        const int timeoutMilliseconds = 3000;
        var key = ProcessKey(child.Id, child.StartTime.ToUniversalTime().Ticks);
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!child.HasExited)
        {
            var name = ReadInstanceName(runDirectory, key);
            if (name != null)
            {
                return name;
            }

            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"进程 {child.Id} 尚未写入实例名，请检查启动日志。");
            }

            child.WaitForExit(pollMilliseconds);
        }

        return null;
    }

    public static bool IsStopRequested(string runDirectory, string? instanceName, string processKey)
    {
        return File.Exists(Path.Combine(runDirectory, StopGroup)) ||
            File.Exists(Path.Combine(runDirectory, StopProcessPrefix + processKey)) ||
            (instanceName is not null && File.Exists(Path.Combine(runDirectory, StopRolePrefix + instanceName)));
    }

    public static string StartupLogDirectory(string runDirectory, int pid, long startedUtcTicks) =>
        Path.Combine(runDirectory, "startup", ProcessKey(pid, startedUtcTicks));
}
