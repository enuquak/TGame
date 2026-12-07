using Google.Protobuf;
using org.apache.zookeeper;
using TGame;
using TGame.Server.Engine;

internal static partial class DockBoardChecks
{
    internal static async Task ZooKeeperAsync(TestServices services, ushort port, CancellationToken stop)
    {
        var root = "/life04-dock-" + Guid.NewGuid().ToString("N");
        var options = new ZooKeeperOptions
        {
            Endpoint = $"127.0.0.1:{port}", DiscoveryRoot = root, WorkerRootPath = root + "/workers",
            SessionTimeoutMilliseconds = 5000, ConnectTimeoutMilliseconds = 3000
        };
        ZooKeeperProxy? active = null;
        async Task<IWorldCheckpointStore> OpenSession(CancellationToken token)
        {
            if (active != null)
            {
                await active.DisposeAsync();
            }
            active = new ZooKeeperProxy(options, services.Log);
            await active.InitializeAsync(token);
            await active.ClaimProcessAsync(ProcessType.SceneSvr, token);
            return active;
        }
        try
        {
            await WorldHandoffChecks.RunAsync(services, stop, coordinator: true, restart: false, dockBoard: true,
                openDockStore: OpenSession);

            var store = active!;
            var other = new SceneDefinition("另一河湾/码头", SceneKind.World, store.Process.Name);
            var initial = ByteString.CopyFromUtf8("other");
            var changed = ByteString.CopyFromUtf8("changed");
            var first = await store.OpenAsync(other, "dock-board", initial, stop);
            Check(first.Data.Equals(initial), "不同世界名读到了主世界的码头档。");
            var written = await store.CommitAsync(other, "dock-board", first, changed, stop);
            var retry = await store.CommitAsync(other, "dock-board", first, changed, stop);
            Check(written == retry, "丢回包后重试同一次 CAS 未得到原结果。");
            var newOwner = await store.OpenAsync(other, "dock-board", initial, stop);
            Check(newOwner.Data.Equals(changed), "接管丢失了已提交的内容。");
            try
            {
                await store.CommitAsync(other, "dock-board", written, initial, stop);
                throw new Exception("旧入口的迟到写覆盖了新入口。");
            }
            catch (IOException)
            {
                // 新入口打开时已封禁旧版本。
            }
        }
        finally
        {
            if (active != null)
            {
                await active.DisposeAsync();
            }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var client = new ZooKeeper(options.Endpoint, options.SessionTimeoutMilliseconds, new ZooKeeperSession());
            try
            {
                if (await client.existsAsync(root).WaitAsync(cleanup.Token) != null)
                {
                    await ZKUtil.deleteRecursiveAsync(client, root).WaitAsync(cleanup.Token);
                }
            }
            finally
            {
                await client.closeAsync();
            }
        }
    }
}
