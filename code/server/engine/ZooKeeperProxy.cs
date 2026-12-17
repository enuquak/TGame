using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using org.apache.zookeeper;

namespace TGame.Server.Engine;

public sealed class ZooKeeperProxy : IAsyncDisposable
{
    private const string NodePrefix = "server-";
    private ZooKeeper? zk;
    private readonly GameLog log;
    private readonly SemaphoreSlim lifecycle = new(1);
    private readonly ZooKeeperOptions options;
    private readonly ZooKeeperSession session = new();
    private readonly Changed processChanges = new();
    private bool disposed;
    private volatile bool initialized;
    private volatile ServerProcess? claimedProcess;
    private int claiming;
    private volatile FrozenDictionary<ServerProcess, DiscoveredProcess>? processSnapshot;
    private int watching;

    public ZooKeeperProxy(ZooKeeperOptions options, GameLog log)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        this.log = log;
    }

    private ZooKeeper Client
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!initialized)
            {
                throw new InvalidOperationException("Initialize the process ZooKeeper proxy before use.");
            }

            return zk!;
        }
    }

    public Task SessionLost
    {
        get
        {
            _ = Client;
            return session.Lost.Task;
        }
    }

    // 只表示本进程在当前会话中的登记状态。
    internal bool IsRegistered
    {
        get
        {
            if (claimedProcess is null)
            {
                return false;
            }

            return !session.Lost.Task.IsCompleted;
        }
    }

    // 容器只负责创建对象，连接建立由宿主显式等待。
    public async Task InitializeAsync(CancellationToken stop = default)
    {
        await lifecycle.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (zk is not null)
            {
                throw new InvalidOperationException("The process ZooKeeper proxy is already initialized.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(options.ConnectTimeoutMilliseconds);
            try
            {
                zk = new ZooKeeper(options.Endpoint, options.SessionTimeoutMilliseconds, session);
                await session.Connected.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                session.CheckActive();
                initialized = true;
            }
            catch
            {
                await CloseAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task RegisterProcessAsync(ServerProcess process, string address, CancellationToken stop,
        long recoveredOperationId = 0)
    {
        _ = process.ProcessId;
        var data = EncodePublication(process, address, recoveredOperationId);
        var client = Client;
        session.CheckActive();
        if (Interlocked.Exchange(ref claiming, 1) != 0)
        {
            throw new InvalidOperationException("This session already requested a process identity.");
        }

        try
        {
            await EnsurePathAsync(options.DiscoveryRoot, stop).ConfigureAwait(false);
            try
            {
                await client.createAsync(ProcessPath(process), data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL)
                    .WaitAsync(stop).ConfigureAwait(false);
            }
            catch (KeeperException.NodeExistsException error)
            {
                throw new InvalidOperationException($"Process {process.Name} is already registered.", error);
            }

            session.CheckActive();
            claimedProcess = process;
        }
        catch
        {
            // 创建结果不确定时也关闭会话，避免遗留临时节点。
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }

        log.Info(ServerLogEvents.ZkRegister, process.Role, detail: address);
    }

    public async IAsyncEnumerable<IReadOnlyDictionary<ServerProcess, DiscoveredProcess>> WatchProcessesAsync(
        ServerConfiguration configuration, [EnumeratorCancellation] CancellationToken stop)
    {
        var local = claimedProcess ?? throw new InvalidOperationException("Register the local process before discovery.");
        if (Interlocked.Exchange(ref watching, 1) != 0)
        {
            throw new InvalidOperationException("Process discovery is already running.");
        }

        try
        {
            while (true)
            {
                session.CheckActive();
                stop.ThrowIfCancellationRequested();
                var children = await Client.getChildrenAsync(options.DiscoveryRoot, processChanges).WaitAsync(stop).ConfigureAwait(false);
                var peers = new List<DiscoveredProcess>();
                foreach (var child in children.Children)
                {
                    var peer = await ReadDiscoveredProcessAsync(child, local, configuration, stop).ConfigureAwait(false);
                    if (peer != null)
                    {
                        peers.Add(peer);
                    }
                }

                // 整批替换，连接维护和并发查询看到同一批完整的进程记录。
                var snapshot = peers.ToFrozenDictionary(peer => peer.Process);
                session.CheckActive();
                stop.ThrowIfCancellationRequested();
                processSnapshot = snapshot;
                yield return snapshot;
                await processChanges.WaitAsync(stop).ConfigureAwait(false);
            }
        }
        finally
        {
            processSnapshot = null;
            Volatile.Write(ref watching, 0);
        }
    }

    internal DiscoveredProcess? FindProcess(ServerProcess process) =>
        GetProcessSnapshot().GetValueOrDefault(process);

    internal IReadOnlyDictionary<ServerProcess, DiscoveredProcess> GetProcessSnapshot()
    {
        session.CheckActive();
        // 监听尚未开始或已结束时，不能把缓存不可用解释为对端已退出。
        return processSnapshot ?? throw new InvalidOperationException("Process discovery has no active snapshot.");
    }

    private async Task<DiscoveredProcess?> ReadDiscoveredProcessAsync(string child, ServerProcess local,
        ServerConfiguration configuration, CancellationToken stop)
    {
        if (!child.StartsWith(NodePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        if (!ServerProcess.TryParse(child[NodePrefix.Length..], out var process))
        {
            log.Error(ServerLogEvents.ZkDiscover, local.Role,
                detail: $"忽略非法进程节点 {child}");
            return null;
        }

        // 主动和被动连接都需要对端身份。无关类型不读取数据，也不设置数据 Watch。
        if (!configuration.Dials(local.Type, process.Type) && !configuration.Dials(process.Type, local.Type))
        {
            return null;
        }

        try
        {
            // 同时监听地址变化；父节点 Watch 只覆盖成员增删。
            var data = await Client.getDataAsync(ProcessPath(process), processChanges).WaitAsync(stop).ConfigureAwait(false);
            if (data.Stat.getEphemeralOwner() == 0)
            {
                throw new InvalidDataException($"Process {process.Name} must use an ephemeral node.");
            }

            var peer = DecodePublication(process, data.Data, data.Stat.getCzxid());
            var previousPeer = processSnapshot?.GetValueOrDefault(process);
            return peer == previousPeer ? previousPeer : peer;
        }
        catch (KeeperException.NoNodeException)
        {
            // 快照读取期间成员离开，父节点 Watch 会触发下一次收敛。
            return null;
        }
        catch (InvalidDataException error)
        {
            // 单条无效记录不能使已有健康连接停止；数据 Watch 保留以等待修正。
            log.Error(ServerLogEvents.ZkDiscover, local.Role,
                peer: process.Name, detail: error.Message);
            return null;
        }
    }

    private string ProcessPath(ServerProcess process) => $"{options.DiscoveryRoot}/{NodePrefix}{process.Name}";

    // 单 Router 的临时节点在创建时一次写入两行。恢复点在这次占号期间保持不变。
    internal static byte[] EncodePublication(ServerProcess process, string address, long recoveredOperationId)
    {
        var endpoint = ValidateAddress(process, address);
        if (recoveredOperationId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recoveredOperationId));
        }

        if (process == RouterOptions.Instance)
        {
            endpoint += "\n" + recoveredOperationId.ToString(CultureInfo.InvariantCulture);
        }
        else if (recoveredOperationId != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recoveredOperationId));
        }

        return Encoding.UTF8.GetBytes(endpoint);
    }

    internal static DiscoveredProcess DecodePublication(ServerProcess process, byte[] data, long creationId)
    {
        long recoveredOperationId = 0;
        var address = Encoding.UTF8.GetString(data);
        if (process == RouterOptions.Instance)
        {
            var separator = address.IndexOf('\n');
            if (separator < 0)
            {
                throw new InvalidDataException("Missing Router recovery position.");
            }

            var operationIdText = address.AsSpan(separator + 1);
            if (!long.TryParse(operationIdText, NumberStyles.None, CultureInfo.InvariantCulture, out recoveredOperationId))
            {
                throw new InvalidDataException("Invalid Router recovery position.");
            }

            address = address[..separator];
        }

        var endpoint = ValidateAddress(process, address);
        return new DiscoveredProcess(process, endpoint, creationId, recoveredOperationId);
    }

    private static string ValidateAddress(ServerProcess process, string address)
    {
        if (address.Contains('\n') ||
            address.Contains('\r') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Host != IPAddress.Loopback.ToString() ||
            uri.Scheme != Uri.UriSchemeHttp ||
            uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
        {
            throw new InvalidDataException($"Unexpected server endpoint for {process.Name}.");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    private async Task EnsurePathAsync(string root, CancellationToken stop)
    {
        var path = "";
        foreach (var segment in root[1..].Split('/'))
        {
            session.CheckActive();
            path += "/" + segment;
            try
            {
                await Client.createAsync(path, [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT)
                    .WaitAsync(stop).ConfigureAwait(false);
            }
            catch (KeeperException.NodeExistsException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private async Task CloseAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        session.Invalidate();
        if (zk is not null)
        {
            await zk.closeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Changed : Watcher
    {
        private readonly Channel<byte> changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        internal ValueTask<byte> WaitAsync(CancellationToken stop) => changes.Reader.ReadAsync(stop);

        public override Task process(WatchedEvent evt)
        {
            changes.Writer.TryWrite(0);
            return Task.CompletedTask;
        }
    }
}
