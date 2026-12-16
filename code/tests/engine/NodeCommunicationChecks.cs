using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal sealed class NodeCommunicationChecks(TestServices services)
{
    internal async Task RunAsync(CancellationToken stop)
    {
        await CheckIncomingValidationAsync(stop);
        await CheckPeerCallsAsync(stop);
        await CheckIncomingRequestsAsync(stop);
        await CheckRejectedHandshakeAsync(stop);
        Console.WriteLine("PASS direct peer RPC payloads, errors, cancellation, disconnect and unsupported requests.");
    }

    private async Task CheckIncomingValidationAsync(CancellationToken stop)
    {
        var node = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), TestNodes.LoadConfiguration());
        var stream = new FrameStream();
        var id = services.IdGenerator.GenId();
        var gate = ServerProcess.FormatName(nameof(ProcessType.GateSvr), 1);
        var router = ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1);

        // 测试 ZooKeeper 未初始化，静态参数必须在查询占号和读取 Hello 前拒绝。
        await ExpectStatusAsync(StatusCode.InvalidArgument,
            () => node.AcceptConnectAsync(gate, "invalid-id", stream, stream, stop));
        await ExpectStatusAsync(StatusCode.InvalidArgument,
            () => node.AcceptConnectAsync(nameof(ProcessType.GateSvr), id, stream, stream, stop));
        await ExpectStatusAsync(StatusCode.InvalidArgument,
            () => node.AcceptConnectAsync(router, id, stream, stream, stop));
        Check(!stream.Output.Reader.TryPeek(out _), "An invalid incoming connection received a Hello.");
    }

    private async Task CheckPeerCallsAsync(CancellationToken stop)
    {
        var configuration = TestNodes.LoadConfiguration();
        var node = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), configuration);
        var peer = new ServerProcess(ProcessType.RouterSvr, 1);
        var stream = new FrameStream();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        stream.Input.Writer.TryWrite(TestNodes.Hello(peer));
        var current = new PeerIdentity(peer, 22);
        var running = node.RunLinkAsync(peer, services.IdGenerator.GenId(), stream, stream, lifetime.Token,
            zkNodeCreationId: current.ZkNodeCreationId);
        try
        {
            await node.FirstLinks.WaitAsync(stop);

            // 相同类型和编号即为同一实例，重新解析出的身份也必须拒绝重复连接。
            var duplicate = ServerProcess.Parse(peer.Name);
            var duplicateStream = new FrameStream();
            duplicateStream.Input.Writer.TryWrite(TestNodes.Hello(duplicate));
            duplicateStream.Input.Writer.Complete();
            await ExpectStatusAsync(StatusCode.AlreadyExists,
                () => node.RunLinkAsync(duplicate, services.IdGenerator.GenId(), duplicateStream, duplicateStream, stop));

            var previous = current with { ZkNodeCreationId = current.ZkNodeCreationId - 1 };
            await ExpectStatusAsync(StatusCode.Unavailable, () => node.CallPeerAsync<Empty>(previous, new Empty(), stop));
            Check(!stream.Output.Reader.TryPeek(out _), "An RPC for an old process was sent to its replacement.");

            var request = new StringValue { Value = "payload" };
            var call = node.CallPeerAsync<StringValue>(new PeerIdentity(duplicate, current.ZkNodeCreationId), request, stop);
            var frame = await stream.Output.Reader.ReadAsync(stop);
            Check(IdText.IsValid(frame.Request.RequestId) && frame.Request.Payload.Unpack<StringValue>().Equals(request),
                "Direct RPC lost its request ID or changed its payload.");
            stream.Input.Writer.TryWrite(RpcFrames.Reply(new StringValue { Value = "reply" }, frame.Request.RequestId));
            Check((await call).Value == "reply", "The peer reply did not reach its caller.");

            var failed = node.CallPeerAsync<Empty>(peer.Name, new Empty(), stop);
            var failedFrame = await stream.Output.Reader.ReadAsync(stop);
            stream.Input.Writer.TryWrite(new Frame
            {
                Reply = new RpcReply
                {
                    RequestId = failedFrame.Request.RequestId,
                    Error = new RpcError { StatusCode = (int)StatusCode.Unimplemented, Detail = "No handler." }
                }
            });
            await ExpectStatusAsync(StatusCode.Unimplemented, () => failed);

            try
            {
                await node.CallPeerAsync<Empty>(peer with { ChannelId = 0 }, new Empty(), stop);
                throw new Exception("Direct RPC accepted a process without a valid instance number.");
            }
            catch (ArgumentException error) when (error.ParamName == "peer")
            {
            }

            var missing = new ServerProcess(ProcessType.ProfileSvr, 1);
            await ExpectStatusAsync(StatusCode.Unavailable, () => node.CallPeerAsync<Empty>(missing, new Empty(), stop));
            var otherRouter = peer with { ChannelId = peer.ChannelId + 1 };
            await ExpectStatusAsync(StatusCode.Unavailable, () => node.CallPeerAsync<Empty>(otherRouter, new Empty(), stop));
            Check(!stream.Output.Reader.TryPeek(out _), "A missing direct peer was routed through another process.");

            using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                cancelled.Cancel();
                try
                {
                    await node.CallPeerAsync<Empty>(peer, new Empty(), cancelled.Token);
                    throw new Exception("Direct RPC ignored caller cancellation.");
                }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
                {
                }
            }

            var disconnected = node.CallPeerAsync<Empty>(peer, new Empty(), stop);
            await stream.Output.Reader.ReadAsync(stop);
            stream.Input.Writer.Complete();
            await running.WaitAsync(stop);
            try
            {
                await disconnected;
                throw new Exception("Disconnect did not fail the pending direct RPC.");
            }
            catch (IOException)
            {
            }

            Check(node.Ready, "A disconnected dependency revoked completed startup readiness.");
            await ExpectStatusAsync(StatusCode.Unavailable, () => node.CallPeerAsync<Empty>(peer.Name, new Empty(), stop));
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await running;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
    }

    private async Task CheckIncomingRequestsAsync(CancellationToken stop)
    {
        var configuration = TestNodes.LoadConfiguration();
        var node = services.CreateNode(new ServerProcess(ProcessType.RouterSvr, 1), configuration);
        var peer = new ServerProcess(ProcessType.SceneSvr, 1);
        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(peer));
        var running = node.RunLinkAsync(peer, services.IdGenerator.GenId(), stream, stream, stop, replyToHello: true);
        try
        {
            var hello = await stream.Output.Reader.ReadAsync(stop);
            Check(hello.Hello == node.Name, "The receiver did not acknowledge the process identity.");

            for (var index = 0; index < 2; index++)
            {
                var requestId = services.IdGenerator.GenId();
                stream.Input.Writer.TryWrite(RpcFrames.Request(new Empty(), requestId));
                var response = await stream.Output.Reader.ReadAsync(stop);
                Check(response.Reply?.RequestId == requestId &&
                    response.Reply.Error?.StatusCode == (int)StatusCode.Unimplemented,
                    "A valid request without a handler must return a correlated Unimplemented error.");
            }

            stream.Input.Writer.TryWrite(new Frame { Request = new RpcRequest { Payload = Any.Pack(new Empty()) } });
            try
            {
                await running.WaitAsync(stop);
                throw new Exception("A malformed request envelope did not terminate its connection.");
            }
            catch (InvalidDataException)
            {
            }
        }
        finally
        {
            stream.Input.Writer.TryComplete();
        }
    }

    private async Task CheckRejectedHandshakeAsync(CancellationToken stop)
    {
        var configuration = TestNodes.LoadConfiguration();
        var node = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), configuration);
        var peer = new ServerProcess(ProcessType.RouterSvr, 1);
        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(new ServerProcess(ProcessType.RouterSvr, 2)));
        try
        {
            await node.RunLinkAsync(peer, services.IdGenerator.GenId(), stream, stream, stop);
            throw new Exception("A mismatched process identity completed its handshake.");
        }
        catch (IOException)
        {
        }

        Check(!node.Ready && !node.FirstLinks.IsCompleted, "A failed handshake satisfied an outgoing dependency.");
    }

    private static async Task ExpectStatusAsync(StatusCode expected, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RpcException error) when (error.StatusCode == expected)
        {
            return;
        }

        throw new Exception($"Expected RPC status {expected}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
