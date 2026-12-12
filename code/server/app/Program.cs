using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TGame;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Gate;
using TGame.Server.Logic;

const int ProcessArgumentCount = 1;
const int RegistrationTimeoutSeconds = 40;
const int ShutdownTimeoutSeconds = 3;
const int StopPollIntervalMilliseconds = 100;
const string Usage = "Usage: TGame.Server <process-type> | " +
    $"{nameof(ProcessType.GMSvr)} coordinator <world> [<entryId> <expectedEpoch> <SceneSvrN>] | " +
    $"{nameof(ProcessType.GMSvr)} time [set <ISO-8601 time with Z or UTC offset>] | " +
    $"{nameof(ProcessType.GMSvr)} farm <ownerId> [migrate <expectedRevision>]";

if (args is ["--help"])
{
    Console.WriteLine(Usage);
    return;
}

bool coordinatorCommand = args.Length is 3 or 6 && args[0] == nameof(ProcessType.GMSvr) && args[1] == "coordinator";
bool timeCommand = args is [nameof(ProcessType.GMSvr), "time"] or [nameof(ProcessType.GMSvr), "time", "set", _];
bool farmCommand = args is [nameof(ProcessType.GMSvr), "farm", _] or [nameof(ProcessType.GMSvr), "farm", _, "migrate", _];
if (args.Length != ProcessArgumentCount && !coordinatorCommand && !timeCommand && !farmCommand)
{
    throw new ArgumentException(Usage);
}

Serilog.Debugging.SelfLog.Enable(TextWriter.Synchronized(Console.Error));

using var log = CreateLog();
var processType = ServerProcess.ParseType(args[0]);

try
{
    DateTimeOffset? targetUtc = null;
    if (timeCommand && args.Length == 4)
    {
        targetUtc = ParseServerTime(args[3]);
    }

    await RunServerAsync(processType, log, targetUtc);
}
catch (Exception error)
{
    log.Error(ServerLogEvents.ProcessFailed, processType.ToString(), detail: error.ToString(), bothPrintConsole: true);
    Environment.ExitCode = 1;
}
finally
{
    Serilog.Debugging.SelfLog.Disable();
}

async Task RunServerAsync(ProcessType processType, GameLog log, DateTimeOffset? targetUtc)
{
    var role = processType.ToString();
    var configuration = ServerConfiguration.LoadSelected();
    log.SetMinimumLevel(configuration.LoggingMinimumLevel);

    // 本机运维命令使用已配置的存档库，不占用进程编号、不发布服务或开放远程写入口。
    await using var app = CreateApplication(configuration, log);
    if (farmCommand)
    {
        var farm = configuration.Farm ?? throw new InvalidDataException("当前配置未启用农场。");
        long? expected = null;
        if (args.Length == 5)
        {
            if (!long.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision < 1)
            {
                throw new ArgumentException("迁移需要预览中显示的正版本号。");
            }
            expected = revision;
        }
        var store = app.Services.GetRequiredService<MongoEntityArchiveStore>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(RegistrationTimeoutSeconds));
        var report = await store.InspectFarmAsync(args[2], farm, expected, deadline.Token);
        Console.WriteLine(JsonSerializer.Serialize(report));
        return;
    }

    var runDirectory = Environment.GetEnvironmentVariable(EngineEnvironment.RunDirectory);
    if (string.IsNullOrWhiteSpace(runDirectory))
    {
        runDirectory = configuration.RunDirectory;
    }

    var runDir = Path.GetFullPath(runDirectory, Directory.GetCurrentDirectory());
    if (!Directory.Exists(runDir))
    {
        throw new DirectoryNotFoundException($"Runtime directory does not exist. Prepare it with the server scripts: {runDir}");
    }

    log.Info(ServerLogEvents.InitStepCompleted, role, detail: "配置加载完成");

    log.Info(ServerLogEvents.InitStepCompleted, role, detail: "app 服务注册及构建完成");
    var zooKeeper = app.Services.GetRequiredService<ZooKeeperProxy>();
    var process = await InitializeZooKeeperAsync(zooKeeper, processType);
    var clock = app.Services.GetRequiredService<ServerClock>();
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(RegistrationTimeoutSeconds)))
    {
        if (timeCommand)
        {
            var receipt = await zooKeeper.ManageServerClockWithReceiptAsync(targetUtc, timeout.Token);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                utc = receipt.Utc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                offsetTicks = receipt.Offset.Ticks
            }));
            return;
        }

        await zooKeeper.InitializeServerClockAsync(clock, timeout.Token);
    }

    var identityKey = WriteProcessIdentity(runDir, process);
    log.OpenServer(process);
    log.Info(ServerLogEvents.InitStepCompleted, role, detail: $"ZK 实例身份 {process.Name} 已占用，类型连接配置已加载");

    var ids = app.Services.GetRequiredService<IdGenerator>();
    await ids.InitializeAsync();
    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: $"{nameof(IdGenerator)} 单例初始化完成");

    var node = app.Services.GetRequiredService<ServerNode>();
    ServerServices.BindProcess(app.Services, node, configuration);

    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: $"{nameof(ServerNode)} 节点创建完成");

    var logicThread = app.Services.GetRequiredService<LogicThread>();
    logicThread.Start();
    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: $"{nameof(LogicThread)} 已启动");
    var gate = process.Type == ProcessType.GateSvr ? app.Services.GetRequiredService<GateWebSockets>() : null;
    var peerAddress = System.Net.IPAddress.Parse(configuration.ZooKeeperOptions.PeerAddress);
    var addresses = await ProcessHost.StartAsync(app, gate, peerAddress: peerAddress);
    log.Info(ServerLogEvents.Listen, process.Role, detail: addresses.Peer);
    if (addresses.Browser != null)
    {
        log.Info(ServerLogEvents.BrowserListen, process.Role, detail: addresses.Browser);
    }

    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "app 初始化完成");

    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    var stop = lifetime.Token;
    using var connections = new CancellationTokenSource();
    // 收到停机信号就关闭投递；根容器异步释放时等待同一次排空。
    using var closeLogicThread = stop.Register(() => { _ = logicThread.StopAsync(); });
    var workers = new List<Task>();
    Task singlePoint = Task.CompletedTask;
    Task sceneHosts = Task.CompletedTask;
    Task finalSaves = Task.CompletedTask;
    try
    {
        workers.Add(SuperviseAsync(WatchStopAsync(runDir, process.Name, identityKey, lifetime), lifetime));
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "停止信号监控已启动");

        workers.Add(SuperviseAsync(WatchZooKeeperSessionAsync(zooKeeper, stop), lifetime));
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "ZooKeeper 会话监控已启动");

        workers.Add(SuperviseAsync(zooKeeper.WatchServerClockAsync(clock, stop), lifetime));
        workers.Add(SuperviseAsync(node.MaintainConnectionsAsync(connections.Token), lifetime));
        if (process.Type == ProcessType.GateSvr)
        {
            workers.Add(SuperviseAsync(app.Services.GetRequiredService<ServerGatePlayerBackend>().RetryClosuresAsync(stop), lifetime));
        }
        if (process.Type == ProcessType.LoginSvr && configuration.EntityStorage is not null)
        {
            workers.Add(SuperviseAsync(app.Services.GetRequiredService<LoginAccounts>().ExpireAsync(stop), lifetime));
        }

        if (process.Type == ProcessType.DBMgrSvr && configuration.EntityStorage is not null)
        {
            if (configuration.MarketCurrency is not null)
            {
                workers.Add(SuperviseAsync(app.Services.GetRequiredService<MarketService>().RecoverAsync(stop), lifetime));
            }
            if (configuration.Mongo is not null)
            {
                var store = app.Services.GetRequiredService<MongoAccountStore>();
                // 即使本轮配置关闭新集市，已有展台仍按保存的截止时间和奖额结清。
                var ledger = app.Services.GetRequiredService<MongoEntityArchiveStore>();
                workers.Add(SuperviseAsync(ledger.RunFairMaintenanceAsync(store, log, process.Role, clock, stop), lifetime));
                workers.Add(SuperviseAsync(ActivityMaintenance.RunAsync(store, log, process.Role, clock, stop), lifetime));
            }
        }

        var entities = app.Services.GetRequiredService<EntityManager>();
        workers.Add(SuperviseAsync(entities.MaintainRegistrationsAsync(connections.Token), lifetime));
        if (process.Type == ProcessType.BaseSvr && configuration.EntityStorage is { } archive)
        {
            workers.Add(SuperviseAsync(app.Services.GetRequiredService<PlayerService>().ReapDisconnectedAsync(node,
                app.Services.GetRequiredService<IEntityCalls>(), configuration, app.Services.GetRequiredService<ISceneDirectory>(), zooKeeper, stop), lifetime));
            finalSaves = entities.DrainPersistentOnStopAsync(archive, process, log, stop);
        }

        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "动态发现与连接维护已启动");

        await node.FirstLinks.WaitAsync(stop);
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "引擎层初始化完成");

        using (var publicationTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            publicationTimeout.CancelAfter(TimeSpan.FromSeconds(RegistrationTimeoutSeconds));
            await zooKeeper.RegisterProcessAsync(process, addresses.Peer, publicationTimeout.Token);
        }

        log.Info(ServerLogEvents.ProcessReady, process.Role, detail: "进程初始化完成");
        if (coordinatorCommand)
        {
            long epoch = 0;
            if (args.Length == 6 && (!IdText.IsValid(args[3]) || !long.TryParse(args[4], out epoch) || epoch < 1))
            {
                throw new ArgumentException("Invalid coordinator entry ID or expected epoch.");
            }
            var reply = await app.Services.GetRequiredService<WorldCoordinatorRpc>().ManageAsync(args[2],
                args.ElementAtOrDefault(3), epoch, args.ElementAtOrDefault(5), stop);
            Console.WriteLine(reply);
            return;
        }
        var points = app.Services.GetRequiredService<ProcessSinglePoints>();
        singlePoint = SuperviseAsync(points.RunAsync(stop), lifetime);
        if (process.Type == ProcessType.SceneSvr && configuration.Scenes.Count > 0)
        {
            var scenes = app.Services.GetRequiredService<ConfiguredScenes>();
            sceneHosts = SuperviseAsync(scenes.RunAsync(stop), lifetime);
        }

        if (process.Type == ProcessType.BaseSvr && configuration.EntitySave is not null)
        {
            var schedule = app.Services.GetRequiredService<EntitySaveScheduler>();
            workers.Add(SuperviseAsync(schedule.RunAsync(stop), lifetime));
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, stop);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
    }
    finally
    {
        lifetime.Cancel();
        try
        {
            // 持久实体拿到 DB 确认后才关闭连接；故障期间保留冻结数据并重试。
            await finalSaves;
            connections.CancelAfter(TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
            await Task.WhenAll(singlePoint, sceneHosts);
        }
        finally
        {
            connections.Cancel();
            try
            {
                await Task.WhenAll(workers);
            }
            finally
            {
                await app.StopAsync(TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
            }
        }
    }
}

static DateTimeOffset ParseServerTime(string value)
{
    const string absoluteTime = @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]{1,7})?)?" +
        @"(Z|[+-][0-9]{2}(:?[0-9]{2})?)\z";
    if (!Regex.IsMatch(value, absoluteTime) ||
        !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var utc))
    {
        throw new ArgumentException("Expected an absolute ISO-8601 time with Z or an explicit UTC offset.", nameof(value));
    }

    return utc;
}

static GameLog CreateLog()
{
    var directory = Environment.GetEnvironmentVariable(EngineEnvironment.RunDirectory);
    if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
    {
        directory = Environment.GetEnvironmentVariable(EngineEnvironment.LogRoot) ?? Path.Combine("logs", "server");
    }

    using var process = Process.GetCurrentProcess();
    return new GameLog(ServerRunFiles.StartupLogDirectory(directory, process.Id, process.StartTime.ToUniversalTime().Ticks));
}

static string WriteProcessIdentity(string runDir, ServerProcess process)
{
    using var currentProcess = Process.GetCurrentProcess();
    var identityKey = ServerRunFiles.ProcessKey(Environment.ProcessId, currentProcess.StartTime.ToUniversalTime().Ticks);
    var identityPath = Path.Combine(runDir, ServerRunFiles.IdentityPrefix + identityKey);
    File.WriteAllText(identityPath + ".tmp", process.Name);
    File.Move(identityPath + ".tmp", identityPath, true);
    return identityKey;
}

static async Task<ServerProcess> InitializeZooKeeperAsync(ZooKeeperProxy zooKeeper, ProcessType processType)
{
    await zooKeeper.InitializeAsync();
    using var claimTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(RegistrationTimeoutSeconds));
    return await zooKeeper.ClaimProcessAsync(processType, claimTimeout.Token);
}

static WebApplication CreateApplication(ServerConfiguration configuration, GameLog log)
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    ServerServices.AddProcessServices(builder.Services, configuration, log);
    return builder.Build();
}


static async Task WatchZooKeeperSessionAsync(ZooKeeperProxy zooKeeper, CancellationToken stop)
{
    await zooKeeper.SessionLost.WaitAsync(stop);
    throw new InvalidOperationException("The process lost its ZooKeeper session.");
}

static async Task WatchStopAsync(string runDir, string processName, string identityKey, CancellationTokenSource lifetime)
{
    while (!ServerRunFiles.IsStopRequested(runDir, processName, identityKey))
    {
        await Task.Delay(StopPollIntervalMilliseconds, lifetime.Token);
    }

    lifetime.Cancel();
}

static async Task SuperviseAsync(Task worker, CancellationTokenSource lifetime)
{
    try
    {
        await worker;
    }
    catch (Exception) when (lifetime.IsCancellationRequested)
    {
    }
    catch
    {
        lifetime.Cancel();
        throw;
    }
}
