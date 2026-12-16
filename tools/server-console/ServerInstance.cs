using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace TGame.ServerConsole;

internal static class ServerStatus
{
    public const string NotStarted = "未启动";
    public const string Starting = "启动中";
    public const string Initializing = "初始化中";
    public const string Ready = "就绪";
    public const string Stopping = "停止中";
    public const string Stopped = "已停止";
    public const string Failed = "异常退出";
}

internal sealed class ServerInstance(string role, int channelId = 1) : IDisposable
{
    internal const int MaxRetainedLines = 1000;
    private const int StopTimeoutSeconds = 10;
    private const int KillTimeoutSeconds = 5;
    private const int HResultCodeMask = 0xffff;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;

    private sealed record Identity(int Pid, long StartedUtcTicks);
    private readonly List<string> lines = [];
    private Process? process;
    private string runDir = "";
    private string logDir = "";
    private long startedUtcTicks;
    private RollingLog? log;
    private RollingLog? startupLog;
    private bool initializing, ready, failed;

    public string Role { get; } = role;
    public int ChannelId { get; } = channelId;
    public string Name { get; } = ServerProcess.FormatName(role, channelId);
    public int? Pid
    {
        get; private set;
    }

    public string Status { get; private set; } = ServerStatus.NotStarted;
    public IReadOnlyList<string> Lines => lines;
    public long LineCount
    {
        get; private set;
    }

    internal bool Alive => process is { HasExited: false };
    private string IdentityPath => Path.Combine(runDir, Name + ".json");
    private string LaunchMarker => Path.Combine(runDir, "starting-" + Name);

    internal void Open(string directory, string logRoot, string snapshot)
    {
        Reset();
        runDir = directory;
        logDir = Path.Combine(logRoot, Name);
        var saved = ReadSavedIdentity();
        Pid = saved?.Pid;
        startedUtcTicks = saved?.StartedUtcTicks ?? 0;
        bool pending = File.Exists(LaunchMarker);
        if (pending || saved != null)
        {
            RestoreProcess(Path.Combine(snapshot, ServerRunFiles.ExecutableName), saved, pending);
        }

        if (pending)
        {
            File.Delete(LaunchMarker);
        }

        if (Pid != null)
        {
            startupLog = new RollingLog(ServerRunFiles.StartupLogDirectory(runDir, Pid.Value, startedUtcTicks), startedUtcTicks);
            log = new RollingLog(logDir, startedUtcTicks);
        }

        Refresh();
    }

    private Identity? ReadSavedIdentity()
    {
        if (!File.Exists(IdentityPath))
        {
            return null;
        }

        var saved = JsonSerializer.Deserialize<Identity>(File.ReadAllText(IdentityPath))
            ?? throw new InvalidDataException(IdentityPath);
        var key = ServerRunFiles.ProcessKey(saved.Pid, saved.StartedUtcTicks);
        var name = ServerRunFiles.ReadInstanceName(runDir, key);
        // 配置加载失败时宿主还没写实例名，仍需按保存的 PID 和启动时间读取启动日志。
        if (name != null && name != Name)
        {
            return null;
        }

        return saved;
    }

    private void RestoreProcess(string exe, Identity? saved, bool pending)
    {
        foreach (var candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            try
            {
                if (!pending && candidate.Id != saved?.Pid)
                {
                    continue;
                }

                long ticks = candidate.StartTime.ToUniversalTime().Ticks;
                var actual = new Identity(candidate.Id, ticks);
                if (!pending && actual != saved)
                {
                    continue;
                }

                if (!string.Equals(candidate.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 控制台可能在启动进程后、保存 PID 前关闭。此时按宿主写下的实例名恢复。
                if (actual != saved && ServerRunFiles.WaitForInstanceName(runDir, candidate) != Name)
                {
                    continue;
                }

                if (process != null)
                {
                    throw new InvalidDataException($"{Name} 在同一会话中有多个实例。");
                }

                process = candidate;
                Pid = candidate.Id;
                startedUtcTicks = ticks;
                if (actual != saved)
                {
                    Save(actual);
                }
            }
            catch (InvalidOperationException) when (candidate.HasExited)
            {
            }
            catch (Win32Exception) when (candidate.HasExited)
            {
            }
            finally
            {
                if (!ReferenceEquals(candidate, process))
                {
                    candidate.Dispose();
                }
            }
        }
    }

    internal void Launch(ProcessStartInfo startInfo)
    {
        File.WriteAllText(LaunchMarker, "");
        Reset();
        process = Process.Start(startInfo) ?? throw new InvalidOperationException($"{Name} 启动失败。");
        Pid = process.Id;
        startedUtcTicks = process.StartTime.ToUniversalTime().Ticks;
        startupLog = new RollingLog(ServerRunFiles.StartupLogDirectory(runDir, Pid.Value, startedUtcTicks), startedUtcTicks);
        log = new RollingLog(logDir, startedUtcTicks);
        Save(new Identity(process.Id, startedUtcTicks));
        File.Delete(LaunchMarker);
        Status = ServerStatus.Starting;
    }

    private void Save(Identity identity)
    {
        File.WriteAllText(IdentityPath + ".tmp", JsonSerializer.Serialize(identity));
        File.Move(IdentityPath + ".tmp", IdentityPath, true);
    }

    internal void Refresh()
    {
        if (Pid == null)
        {
            return;
        }

        try
        {
            startupLog?.ReadAvailable(line => AddLine(line, Role));
            log?.ReadAvailable(line => AddLine(line, Name));
        }
        catch (IOException e) when (e is DirectoryNotFoundException || (e.HResult & HResultCodeMask) is SharingViolation or LockViolation)
        {
            // 分片滚动或暂时锁定时，下次刷新继续读取，不改变已知的进程状态。
        }

        if (lines.Count > MaxRetainedLines)
        {
            lines.RemoveRange(0, lines.Count - MaxRetainedLines);
        }

        var processKey = ServerRunFiles.ProcessKey(Pid.Value, startedUtcTicks);
        bool stopping = ServerRunFiles.IsStopRequested(runDir, Name, processKey);
        if (failed)
        {
            Status = ServerStatus.Failed;
            return;
        }

        if (!Alive)
        {
            Status = stopping ? ServerStatus.Stopped : ServerStatus.Failed;
            return;
        }

        if (stopping)
        {
            Status = ServerStatus.Stopping;
            return;
        }

        if (ready)
        {
            Status = ServerStatus.Ready;
            return;
        }

        Status = initializing ? ServerStatus.Initializing : ServerStatus.Starting;
    }

    private void AddLine(string line, string expectedInstance)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            if (row.GetProperty(ServerLogFields.Role).GetString() != Role ||
                row.GetProperty(ServerLogFields.Pid).GetInt32() != Pid)
            {
                return;
            }

            if (row.TryGetProperty(ServerLogFields.Instance, out var instance) && instance.GetString() != expectedInstance)
            {
                return;
            }

            if (row.TryGetProperty(ServerLogFields.Time, out var time) && time.ValueKind == JsonValueKind.String &&
                time.TryGetDateTimeOffset(out var stamp) && stamp.UtcTicks < startedUtcTicks)
            {
                return;
            }

            ApplyEvent(row.GetProperty(ServerLogFields.Event).GetString());
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A damaged record is still visible for diagnosis, but cannot change process state.
        }

        lines.Add(line);
        LineCount++;
    }

    private void ApplyEvent(string? name)
    {
        switch (name)
        {
            case ServerLogEvents.Listen:
                initializing = true;
                break;
            case ServerLogEvents.ProcessReady:
                ready = true;
                break;
            case ServerLogEvents.ProcessFailed:
                failed = true;
                break;
        }
    }

    internal async Task StopAsync(Action<string> report)
    {
        if (process is not { HasExited: false } child)
        {
            return;
        }

        var stopMarker = Path.Combine(runDir, ServerRunFiles.StopProcessPrefix + ServerRunFiles.ProcessKey(child.Id, startedUtcTicks));
        File.WriteAllText(stopMarker, "");
        Status = ServerStatus.Stopping;
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(StopTimeoutSeconds));
        }
        catch (TimeoutException)
        {
            if (!child.HasExited)
            {
                report($"{Name} 超过 {StopTimeoutSeconds} 秒未退出，终止进程 {child.Id}。");
                try
                {
                    child.Kill();
                }
                catch (InvalidOperationException) when (child.HasExited)
                {
                }
            }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(KillTimeoutSeconds));
        }
        Refresh();
    }

    private void Reset()
    {
        Dispose();
        process = null;
        Pid = null;
        log = null;
        startupLog = null;
        lines.Clear();
        LineCount = 0;
        initializing = ready = failed = false;
        Status = ServerStatus.NotStarted;
    }

    public void Dispose() => process?.Dispose();
}
