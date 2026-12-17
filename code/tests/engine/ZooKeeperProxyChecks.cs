using System.Text;
using org.apache.zookeeper;
using TGame;
using TGame.Server;
using TGame.Server.Engine;

internal static class ZooKeeperProxyChecks
{
    private static readonly ServerProcess Process = new(ProcessType.RouterSvr, 1);
    private const string Address = "http://127.0.0.1:12345";
    private const string ReplacementAddress = "http://127.0.0.1:12346";
    private const int TimeoutSeconds = 10;

    private sealed class WatcherStub : Watcher
    {
        public override Task process(WatchedEvent evt) => Task.CompletedTask;
    }

    internal static async Task CheckSessionAsync(GameLog log)
    {
        var options = TestServices.LocalZooKeeperOptions() with { Endpoint = "127.0.0.1:invalid-port" };
        await using var proxy = new ZooKeeperProxy(options, log);
        Check(!proxy.IsRegistered, "An inactive session cannot serve.");
        Expect<InvalidOperationException>(() => proxy.FindProcess(Process));
        Expect<InvalidOperationException>(() => _ = proxy.SessionLost);
        Expect<InvalidOperationException>(() => proxy.GetProcessSnapshot());
        await using var earlyClaim = new ZooKeeperProxy(options, log);
        await ExpectAsync<InvalidOperationException>(() => earlyClaim.RegisterProcessAsync(Process, Address, CancellationToken.None));
        // 过早认领应只拒绝调用；之后初始化仍应进入地址解析，而非实例已被释放。
        await ExpectAsync<FormatException>(() => earlyClaim.InitializeAsync());

        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var writeZkLog = ZooKeeper.LogToFile;
        ZooKeeper.LogToFile = false;
        using var pendingStop = new CancellationTokenSource();
        await using var pending = new ZooKeeperProxy(options with { Endpoint = listener.LocalEndpoint.ToString()! }, log);
        var initializing = pending.InitializeAsync(pendingStop.Token);
        try
        {
            // 本地端口只接收连接，不完成 ZK 握手；初始化期间不能公开会话。
            Expect<InvalidOperationException>(() => _ = pending.SessionLost);
        }
        finally
        {
            pendingStop.Cancel();
            try
            {
                await ExpectAsync<OperationCanceledException>(() => initializing);
            }
            finally
            {
                listener.Stop();
                ZooKeeper.LogToFile = writeZkLog;
            }
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => proxy.InitializeAsync(cancelled.Token));
        Expect<ArgumentException>(() => new ZooKeeperProxy(options with { DiscoveryRoot = "/bad//root" }, log));
        Expect<ArgumentOutOfRangeException>(() => new ZooKeeperProxy(options with { SessionTimeoutMilliseconds = 0 }, log));
        Check(!proxy.IsRegistered, "An inactive session cannot serve.");

        var initial = new ZooKeeperSession();
        initial.StateChanged(Watcher.Event.KeeperState.Disconnected);
        Expect<InvalidOperationException>(initial.CheckActive);
        Check(!initial.Lost.Task.IsCompleted, "An initial connection attempt must not lose an unestablished session.");
        initial.StateChanged(Watcher.Event.KeeperState.SyncConnected);
        initial.CheckActive();
        initial.Invalidate();
        Expect<InvalidOperationException>(initial.CheckActive);

        foreach (var state in new[] { Watcher.Event.KeeperState.Disconnected, Watcher.Event.KeeperState.Expired, Watcher.Event.KeeperState.AuthFailed })
        {
            var session = new ZooKeeperSession();
            session.StateChanged(Watcher.Event.KeeperState.SyncConnected);
            session.CheckActive();
            session.StateChanged(state);
            Check(session.Lost.Task.IsCompletedSuccessfully, "A failed session must notify all users.");
            Expect<InvalidOperationException>(session.CheckActive);
            session.StateChanged(Watcher.Event.KeeperState.SyncConnected);
            Expect<InvalidOperationException>(session.CheckActive);
        }

        var rejected = new ZooKeeperSession();
        rejected.StateChanged(Watcher.Event.KeeperState.AuthFailed);
        Check(rejected.Connected.Task.IsCompletedSuccessfully, "Authentication failure must unblock initialization.");
        Expect<InvalidOperationException>(rejected.CheckActive);
        Console.WriteLine("PASS ZooKeeper initialization guards and terminal session loss after disconnect, expiry, auth failure and disposal.");
    }

    public static async Task RunAsync(GameLog log)
    {
        var configuration = ServerConfiguration.LoadSelected();
        var configured = configuration.ZooKeeperOptions;
        var options = configured with { DiscoveryRoot = configured.DiscoveryRoot + "/dynamic-check-" + Guid.NewGuid().ToString("N") };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
        var stop = deadline.Token;
        var owner = new ZooKeeper(options.Endpoint, options.SessionTimeoutMilliseconds, new WatcherStub());
        await using var proxy = new ZooKeeperProxy(options, log);
        await proxy.InitializeAsync(stop);
        var gate = new ServerProcess(ProcessType.GateSvr, 1);
        var scene = new ServerProcess(ProcessType.SceneSvr, 1);
        var path = options.DiscoveryRoot + "/server-" + Process.Name;
        var gatePath = options.DiscoveryRoot + "/server-" + gate.Name;
        try
        {
            var prefix = "";
            foreach (var segment in options.DiscoveryRoot[1..].Split('/'))
            {
                prefix += "/" + segment;
                try
                {
                    await owner.createAsync(prefix, [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT).WaitAsync(stop);
                }
                catch (KeeperException.NodeExistsException)
                {
                }
            }

            var publication = ZooKeeperProxy.EncodePublication(Process, Address, 42);
            await owner.createAsync(path, publication, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
            await using var duplicate = new ZooKeeperProxy(options, log);
            await duplicate.InitializeAsync(stop);
            await ExpectAsync<InvalidOperationException>(() => duplicate.RegisterProcessAsync(Process, ReplacementAddress, stop));
            Check(!duplicate.IsRegistered, "A duplicate registration switched channels.");
            var original = await owner.getDataAsync(path).WaitAsync(stop);
            Check(original.Data.SequenceEqual(publication), "Registration changed another process's publication.");

            var scenePath = options.DiscoveryRoot + "/server-" + scene.Name;
            await owner.createAsync(scenePath, Encoding.UTF8.GetBytes(Address), ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
            var local = new ServerProcess(ProcessType.BaseSvr, 7);
            Check(!proxy.IsRegistered, "A connected session has not yet registered a process.");
            await proxy.RegisterProcessAsync(local, ReplacementAddress, stop);
            Check(proxy.IsRegistered, "Registration did not activate the requested process.");
            await ExpectAsync<InvalidOperationException>(() => proxy.RegisterProcessAsync(Process, Address, stop));

            Expect<InvalidOperationException>(() => proxy.FindProcess(Process));
            await using (var discovery = proxy.WatchProcessesAsync(configuration, stop).GetAsyncEnumerator(stop))
            {
                Check(await discovery.MoveNextAsync(), "Discovery did not produce its initial snapshot.");
                Check(discovery.Current.Count == 1 && discovery.Current.ContainsKey(Process),
                    "BaseSvr should see its outgoing RouterSvr, excluding itself and unrelated SceneSvr.");
                Check(ReferenceEquals(proxy.GetProcessSnapshot(), discovery.Current),
                    "Process lookups must use the published snapshot.");
                var router = discovery.Current[Process];
                Check(router.Address == Address && router.RecoveredOperationId == 42, "Lost Router recovery position.");
                Check(ReferenceEquals(proxy.FindProcess(Process), router),
                    "Discovery and cache must share the same process record.");
                Check(proxy.FindProcess(local) == null && proxy.FindProcess(scene) == null,
                    "The local process and unrelated types must not enter the cache.");

                await using var duplicateWatch = proxy.WatchProcessesAsync(configuration, stop).GetAsyncEnumerator(stop);
                await ExpectAsync<InvalidOperationException>(() => duplicateWatch.MoveNextAsync().AsTask());
                await owner.createAsync(options.DiscoveryRoot + "/server-Unknown1", [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
                await Until(items => items.Count == 1);
                await owner.createAsync(gatePath, Encoding.UTF8.GetBytes(Address), ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
                await Until(items => items.ContainsKey(gate));
                var firstGate = discovery.Current[gate];
                Check(proxy.FindProcess(gate) == firstGate, "Missing incoming GateSvr in the cache.");

                await owner.deleteAsync(gatePath).WaitAsync(stop);
                await owner.createAsync(gatePath, Encoding.UTF8.GetBytes(Address), ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).WaitAsync(stop);
                await Until(items => items.TryGetValue(gate, out var peer) &&
                    peer.ZkNodeCreationId != firstGate.ZkNodeCreationId);
                var replacement = discovery.Current[gate];
                Check(proxy.FindProcess(gate) == replacement, "The cache retained the previous lifetime.");

                await owner.setDataAsync(gatePath, Encoding.UTF8.GetBytes(ReplacementAddress)).WaitAsync(stop);
                await Until(items => items.GetValueOrDefault(gate)?.Address == ReplacementAddress);
                var updated = replacement with { Address = ReplacementAddress };
                Check(proxy.FindProcess(gate) == updated, "An address update must preserve the creation ID.");

                await owner.deleteAsync(gatePath).WaitAsync(stop);
                await Until(items => !items.ContainsKey(gate));
                Check(proxy.FindProcess(gate) == null, "The removed GateSvr remained in the cache.");
                Check(ReferenceEquals(proxy.FindProcess(Process), router),
                    "The unchanged RouterSvr must keep the same process record across GateSvr changes.");

                async Task Until(Func<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>, bool> predicate)
                {
                    do
                    {
                        Check(await discovery.MoveNextAsync(), "Discovery ended before a member change.");
                    }
                    while (!predicate(discovery.Current));
                }
            }

            Expect<InvalidOperationException>(() => proxy.FindProcess(Process));
            var lost = proxy.SessionLost;
            await using var restarted = proxy.WatchProcessesAsync(configuration, stop).GetAsyncEnumerator(stop);
            Check(await restarted.MoveNextAsync() && proxy.FindProcess(Process) != null, "Discovery did not restart.");
            await proxy.DisposeAsync();
            Expect<InvalidOperationException>(() => proxy.FindProcess(Process));
            Check(!proxy.IsRegistered, "The closed session retained its registration.");
            Check(lost.IsCompletedSuccessfully, "Disposal must invalidate the session.");
            await owner.deleteAsync(path).WaitAsync(stop);
            await using var next = new ZooKeeperProxy(options, log);
            await next.InitializeAsync(stop);
            await next.RegisterProcessAsync(Process, Address, stop);
            var reclaimed = await owner.getDataAsync(path).WaitAsync(stop);
            Check(reclaimed.Stat.getEphemeralOwner() != 0 && reclaimed.Stat.getCzxid() != original.Stat.getCzxid(),
                "A released number should be reusable with a new ephemeral node.");
            Console.WriteLine("PASS ZK identity contention, inbound/outbound peer cache, replacement, removal and reuse.");
        }
        finally
        {
            await proxy.DisposeAsync();
            // 只清理本检查生成的独立根目录。
            var children = await owner.getChildrenAsync(options.DiscoveryRoot);
            foreach (var child in children.Children)
            {
                await owner.deleteAsync(options.DiscoveryRoot + "/" + child);
            }

            await owner.deleteAsync(options.DiscoveryRoot);
            await owner.closeAsync();
        }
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

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }

        throw new Exception($"Expected {typeof(T).Name}.");
    }
}
