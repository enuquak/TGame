using System.Net;
using System.Diagnostics;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using TGame;
using TGame.Server;
using TGame.Server.Engine;

const int ProcessArgumentCount = 2;
const int RegistrationTimeoutSeconds = 40;
const int ShutdownTimeoutSeconds = 3;
const int StopPollIntervalMilliseconds = 100;

if (args.Length != ProcessArgumentCount)
{
    throw new ArgumentException("Usage: TGame.Server <process-type> <channel-id>");
}

Serilog.Debugging.SelfLog.Enable(TextWriter.Synchronized(Console.Error));

using var log = CreateLog();
var process = ServerProcess.Parse(args[0], args[1]);

try
{
    await RunServerAsync(process, log);
}
catch (Exception error)
{
    log.Error(ServerLogEvents.ProcessFailed, process.Role, detail: error.ToString(), bothPrintConsole: true);
    Environment.ExitCode = 1;
}
finally
{
    Serilog.Debugging.SelfLog.Disable();
}

async Task RunServerAsync(ServerProcess process, GameLog log)
{
    var role = process.Role;
    var configuration = ServerConfiguration.LoadSelected();
    log.SetMinimumLevel(configuration.LoggingMinimumLevel);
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

    // 启动器在连接 ZooKeeper 前就需要区分同一可执行文件的各个实例。
    var identityKey = WriteProcessIdentity(runDir, process);
    log.Info(ServerLogEvents.InitStepCompleted, role, detail: "配置加载完成");

    await using var app = CreateApplication(configuration, log, process);
    log.Info(ServerLogEvents.InitStepCompleted, role, detail: "app 服务注册及构建完成");
    var zooKeeper = app.Services.GetRequiredService<ZooKeeperProxy>();
    await zooKeeper.InitializeAsync();

    var node = app.Services.GetRequiredService<ServerNode>();
    long recoveredOperationId = 0;
    EntityRouterRegistryManager? registry = null;
    if (process == RouterOptions.Instance)
    {
        registry = app.Services.GetRequiredService<EntityRouterRegistryManager>();
        recoveredOperationId = registry.RestoreAndBind(node.Methods);
        log.Info(ServerLogEvents.InitStepCompleted, role, detail: $"Router 本地恢复完成，操作号 {recoveredOperationId}");
    }

    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: $"{nameof(ServerNode)} 节点创建完成");

    var logicThread = app.Services.GetRequiredService<LogicThread>();
    logicThread.Start();
    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: $"{nameof(LogicThread)} 已启动");
    await InitializeApplicationAsync(app, process, log);

    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    var stop = lifetime.Token;
    // 收到停机信号就关闭投递；根容器异步释放时等待同一次排空。
    using var closeLogicThread = stop.Register(() => { _ = logicThread.StopAsync(); });
    var workers = new List<Task>();
    try
    {
        using (var registration = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            registration.CancelAfter(TimeSpan.FromSeconds(RegistrationTimeoutSeconds));
            await zooKeeper.RegisterProcessAsync(process, app.Urls.Single(), registration.Token, recoveredOperationId);
        }

        log.OpenServer(process);
        log.Info(ServerLogEvents.InitStepCompleted, role, detail: $"ZK 实例 {process.Name} 已登记");
        workers.Add(SuperviseAsync(WatchStopAsync(runDir, process.Name, identityKey, lifetime), lifetime));
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "停止信号监控已启动");

        workers.Add(SuperviseAsync(WatchZooKeeperSessionAsync(zooKeeper, stop), lifetime));
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "ZooKeeper 会话监控已启动");

        if (registry is not null)
        {
            workers.Add(SuperviseAsync(registry.StorageFailure.WaitAsync(stop), lifetime));
        }
        else if (configuration.Dials(process.Type, ProcessType.RouterSvr))
        {
            var entities = app.Services.GetRequiredService<EntityManager>();
            var registrations = logicThread.InvokeAsync(() => entities.MaintainRegistrationsAsync(stop), stop);
            workers.Add(SuperviseAsync(registrations, lifetime));
        }

        workers.Add(SuperviseAsync(node.MaintainConnectionsAsync(stop), lifetime));
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "动态发现与连接维护已启动");

        await node.FirstLinks.WaitAsync(stop);
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "引擎层初始化完成");

        log.Info(ServerLogEvents.ProcessReady, process.Role, detail: "进程初始化完成");
        await Task.WhenAll(workers);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
    }
    finally
    {
        lifetime.Cancel();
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
    ServerRunFiles.WriteInstanceName(runDir, identityKey, process.Name);
    return identityKey;
}

static WebApplication CreateApplication(ServerConfiguration configuration, GameLog log, ServerProcess process)
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    ServerServices.AddProcessServices(builder.Services, configuration, log, process);
    return builder.Build();
}

static async Task InitializeApplicationAsync(WebApplication app, ServerProcess process, GameLog log)
{
    var serverOptions = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
    serverOptions.Listen(IPAddress.Loopback, 0, listen =>
    {
        listen.Protocols = process.Type == ProcessType.GateSvr ? HttpProtocols.Http1 : HttpProtocols.Http2;
    });

    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "app 监听配置完成");
    if (process.Type != ProcessType.GateSvr)
    {
        app.MapGrpcService<LinkService>();
        log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "gRPC 服务映射完成");
    }

    await app.StartAsync();
    var address = app.Urls.Single();
    log.Info(ServerLogEvents.Listen, process.Role, detail: address);
    log.Info(ServerLogEvents.InitStepCompleted, process.Role, detail: "app 初始化完成");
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
