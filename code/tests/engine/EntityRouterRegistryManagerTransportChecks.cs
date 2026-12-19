using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class EntityRouterRegistryManagerTransportChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var directory = Directory.CreateTempSubdirectory("tgame-router-");
        try
        {
            var options = new RouterOptions { DataDirectory = directory.FullName, SnapshotInterval = 3 };
            await CheckRegistrationRepliesAsync(services, options, stop);
            var legacyDirectory = directory.CreateSubdirectory("legacy");
            await CheckLegacyJournalAsync(services.Log, legacyDirectory.FullName, stop);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckRegistrationRepliesAsync(TestServices services, RouterOptions options, CancellationToken stop)
    {
        var router = RouterOptions.Instance;
        var host = new ServerProcess(ProcessType.BaseSvr, 1);
        var node = services.CreateNode(router, TestNodes.LoadConfiguration());
        const long zkNodeCreationId = 23;
        var snapshot = new Dictionary<ServerProcess, DiscoveredProcess>
        {
            [host] = new(host, "http://127.0.0.1:12345", zkNodeCreationId)
        };
        var id = UInt128.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var process = new PeerIdentity(host, zkNodeCreationId);
        using (var registry = new EntityRouterRegistryManager(() => snapshot, options, services.Log))
        {
            registry.RestoreAndBind(node.Methods);
            await CheckRpcRepliesAsync(node, registry, process, id, stop);

            // 操作 3 生成非空快照，操作 4 只追加到 WAL。
            await registry.RegisterEntityAsync(process, new ReqRegisterRouterEntity { EntityId = "102" }, stop);
        }

        using var restarted = new EntityRouterRegistryManager(() => snapshot, options, services.Log);
        var recovered = restarted.RestoreAndBind(new PeerRpcMethods());
        var fromSnapshot = await restarted.FindEntityRegistrationAsync(id, stop);
        var fromJournal = await restarted.FindEntityRegistrationAsync("102", stop);
        if (recovered != 4 ||
            fromSnapshot != process ||
            fromJournal != process)
        {
            throw new Exception("Router did not recover both the snapshot and the following registration.");
        }
    }

    private static async Task CheckLegacyJournalAsync(GameLog log, string directory, CancellationToken stop)
    {
        // 用 7c9d7e3 的协议编码。快照 2 登记 101、102，随后 WAL 3 撤销 101。
        var legacyJournal = Convert.FromBase64String("""
            EAAAAO////9UR1IxAgAAAAIAAAAAAAAAHE0pfrK1BjATjvo2+gkuJQN+aiGN9X1n2g74W1Amzyso
            AAAA1////wgCEghCYXNlU3ZyMRgXIhgKCgoDMTAxEgMyMDEKCgoDMTAyEgMyMDLSsDZf9EdNqZ12
            voJtsdGszNp+KEtaRHr8pGSbCOR0mR4AAADh////CAMSCEJhc2VTdnIxGBciDgoMCgMxMDESAzIw
            MRgByXOI8UZZ6jJDgPodUDtctKXlwIuPNDsBICpZtptases=
            """);
        var path = Path.Combine(directory, "ownership.bin");
        File.WriteAllBytes(path, legacyJournal);

        var options = new RouterOptions { DataDirectory = directory };
        var host = new ServerProcess(ProcessType.BaseSvr, 1);
        var process = new PeerIdentity(host, 23);
        var snapshot = new Dictionary<ServerProcess, DiscoveredProcess>
        {
            [host] = new(host, "http://127.0.0.1:12345", process.ZkNodeCreationId)
        };

        // 先回放旧文件，再从升级后的快照重启，两个阶段都应只剩 102。
        for (var startup = 0; startup < 2; startup++)
        {
            using var registry = new EntityRouterRegistryManager(() => snapshot, options, log);
            var recovered = registry.RestoreAndBind(new PeerRpcMethods());
            var removed = await registry.FindEntityRegistrationAsync("101", stop);
            var retained = await registry.FindEntityRegistrationAsync("102", stop);
            if (recovered != 3 ||
                removed is not null ||
                retained != process)
            {
                throw new Exception("Router changed the recovered state while upgrading the legacy journal.");
            }
        }

        // 跳过首帧的长度及其反码，确认文件已升级，避免两次启动都走旧版回放。
        var upgraded = File.ReadAllBytes(path);
        if (!upgraded.AsSpan(8, 4).SequenceEqual("TGR2"u8))
        {
            throw new Exception("Router did not upgrade the legacy snapshot format.");
        }
    }

    private static async Task CheckRpcRepliesAsync(
        ServerNode node,
        EntityRouterRegistryManager registry,
        PeerIdentity process,
        string id,
        CancellationToken stop)
    {
        var host = process.Process;
        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(host));
        var link = node.RunLinkAsync(host, "1", stream, stream, stop, zkNodeCreationId: process.ZkNodeCreationId);
        try
        {
            var registration = new ReqRegisterRouterEntity { EntityId = id };
            stream.Input.Writer.TryWrite(RpcFrames.Request(registration, "2"));
            var response = await stream.Output.Reader.ReadAsync(stop);
            var registrationResponse = PeerLink.ReadReply<RspRegisterRouterEntity>(response.Reply);
            var actual = await registry.FindEntityRegistrationAsync(id, stop);
            if (response.Reply.RequestId != "2" ||
                registrationResponse.OperationId != 1 ||
                actual != process)
            {
                throw new Exception("The transport lost the registering peer or its ZooKeeper node creation ID.");
            }

            var cancellation = new ReqCancelRegisterRouterEntity { EntityId = id };
            stream.Input.Writer.TryWrite(RpcFrames.Request(cancellation, "3"));
            var cancellationReply = await stream.Output.Reader.ReadAsync(stop);
            var cancellationResponse = PeerLink.ReadReply<RspCancelRegisterRouterEntity>(cancellationReply.Reply);
            var afterCancellation = await registry.FindEntityRegistrationAsync(id, stop);
            if (cancellationResponse.OperationId != 2 || afterCancellation is not null)
            {
                throw new Exception("The cancellation did not reach the router.");
            }

            var change = new RouterEntityChange { EntityId = id };
            var batch = new ReqBatchChangeRouterEntities { Changes = { change } };
            stream.Input.Writer.TryWrite(RpcFrames.Request(batch, "4"));
            var invalidReply = await stream.Output.Reader.ReadAsync(stop);
            var afterInvalidBatch = await registry.FindEntityRegistrationAsync(id, stop);
            if (invalidReply.Reply.Error?.StatusCode != (int)StatusCode.InvalidArgument ||
                afterInvalidBatch is not null)
            {
                throw new Exception("A missing change type must be rejected without registering the entity.");
            }

            change.ChangeType = RouterEntityChangeType.Register;
            stream.Input.Writer.TryWrite(RpcFrames.Request(batch, "5"));
            var batchReply = await stream.Output.Reader.ReadAsync(stop);
            var batchResponse = PeerLink.ReadReply<RspBatchChangeRouterEntities>(batchReply.Reply);
            if (batchResponse.OperationId != 3)
            {
                throw new Exception("The batch reply lost the durable operation ID.");
            }
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }
    }
}
