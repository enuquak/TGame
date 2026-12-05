using System.Text;
using System.Text.Json;
using org.apache.zookeeper;

namespace TGame.Server.Engine;

public sealed partial class ZooKeeperProxy : ISceneDirectory
{
    public async Task<IAsyncDisposable> PublishAsync(SceneDefinition definition, SceneLocation location, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var process = Process;
        if (process.Type != ProcessType.SceneSvr || process.Name != definition.Host)
        {
            throw new InvalidOperationException($"Only the claimed scene host {definition.Host} can publish {definition.Name}.");
        }

        if (!ValidLocation(location))
        {
            throw new ArgumentException("Invalid scene or entry ID.", nameof(location));
        }

        var root = SceneRoot(definition);
        await EnsurePathAsync(root, stop).ConfigureAwait(false);
        var processPath = ProcessPath(process);
        var claim = await Client.existsAsync(processPath).WaitAsync(stop).ConfigureAwait(false);
        var owner = Client.getSessionId();
        if (claim is null || owner == 0 || claim.getEphemeralOwner() != owner)
        {
            throw new InvalidOperationException($"The current session does not own {process.Name}.");
        }

        var generation = claim.getCzxid();
        var path = $"{root}/{generation:x16}-{Guid.NewGuid():N}";
        var data = JsonSerializer.SerializeToUtf8Bytes(location);
        session.CheckActive();
        stop.ThrowIfCancellationRequested();
        try
        {
            // 发出写请求后等待服务端应答，再处理取消，避免补偿先于创建。
            await Client.createAsync(path, data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL).ConfigureAwait(false);
            var current = await Client.existsAsync(processPath).WaitAsync(stop).ConfigureAwait(false);
            if (current is null || current.getCzxid() != generation || current.getEphemeralOwner() != owner)
            {
                throw new InvalidOperationException($"Scene host {process.Name} lost its claim during publication.");
            }

            session.CheckActive();
            stop.ThrowIfCancellationRequested();
            return new ScenePublication(this, path);
        }
        catch (KeeperException.NodeExistsException)
        {
            // 碰撞的路径属于已有发布，不能撤销它。
            throw;
        }
        catch
        {
            await WithdrawSceneAsync(path).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<SceneLocation?> ResolveAsync(SceneDefinition definition, CancellationToken stop)
    {
        session.CheckActive();
        stop.ThrowIfCancellationRequested();
        if (!ServerProcess.TryParse(definition.Host, out var host) || host.Type != ProcessType.SceneSvr)
        {
            return null;
        }

        var root = SceneRoot(definition);
        var processPath = ProcessPath(host);
        var claim = await Client.existsAsync(processPath).WaitAsync(stop).ConfigureAwait(false);
        if (claim is null || claim.getEphemeralOwner() == 0)
        {
            return null;
        }

        try
        {
            var children = await Client.getChildrenAsync(root).WaitAsync(stop).ConfigureAwait(false);
            var prefix = $"{claim.getCzxid():x16}-";
            SceneLocation? result = null;
            foreach (var child in children.Children)
            {
                if (!child.StartsWith(prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(child.AsSpan(prefix.Length), "N", out _))
                {
                    continue;
                }

                var leaf = await Client.getDataAsync($"{root}/{child}").WaitAsync(stop).ConfigureAwait(false);
                if (leaf.Stat.getEphemeralOwner() != claim.getEphemeralOwner())
                {
                    continue;
                }

                var location = JsonSerializer.Deserialize<SceneLocation>(leaf.Data);
                if (result is not null || !ValidLocation(location))
                {
                    return null;
                }

                result = location;
            }

            // 避免读取期间发布集合变更，或同名进程重新占号后仍返回旧入口。
            var directory = await Client.existsAsync(root).WaitAsync(stop).ConfigureAwait(false);
            var current = await Client.existsAsync(processPath).WaitAsync(stop).ConfigureAwait(false);
            session.CheckActive();
            if (directory is null ||
                directory.getPzxid() != children.Stat.getPzxid() ||
                current is null ||
                current.getCzxid() != claim.getCzxid() ||
                current.getEphemeralOwner() != claim.getEphemeralOwner())
            {
                return null;
            }

            return result;
        }
        catch (KeeperException.NoNodeException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string SceneRoot(SceneDefinition definition)
    {
        // 名称按字节编码成单段，场景名中的分隔符不能改变目录层次。
        var name = Convert.ToHexString(Encoding.UTF8.GetBytes(definition.Name));
        return $"{options.DiscoveryRoot}/scenes/{definition.Host}/{definition.Kind}/{name}";
    }

    private static bool ValidLocation(SceneLocation? location) =>
        location is not null && IdText.IsValid(location.SceneId) && IdText.IsValid(location.EntryId);

    private async Task WithdrawSceneAsync(string path)
    {
        if (disposed)
        {
            return;
        }

        try
        {
            await DeleteOwnedSceneAsync(path).ConfigureAwait(false);
        }
        catch when (!disposed)
        {
            // 删除应答可能丢失。在原会话中重查独立路径，必要时再次删除。
            try
            {
                await DeleteOwnedSceneAsync(path).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private async Task DeleteOwnedSceneAsync(string path)
    {
        using var timeout = new CancellationTokenSource(options.ConnectTimeoutMilliseconds);
        var client = Client;
        var stat = await client.existsAsync(path).WaitAsync(timeout.Token).ConfigureAwait(false);
        if (stat is null || stat.getEphemeralOwner() != client.getSessionId())
        {
            return;
        }

        try
        {
            await client.deleteAsync(path, stat.getVersion()).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (KeeperException.NoNodeException)
        {
            // 先前的删除可能已经成功。
        }
    }

    private sealed class ScenePublication(ZooKeeperProxy proxy, string path) : IAsyncDisposable
    {
        private Task? withdrawal;

        public ValueTask DisposeAsync()
        {
            lock (this)
            {
                withdrawal ??= proxy.WithdrawSceneAsync(path);
                return new ValueTask(withdrawal);
            }
        }
    }
}
