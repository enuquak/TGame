using Google.Protobuf.WellKnownTypes;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal sealed class RpcChecks(TestServices services)
{
    public void CheckTransportBoundary()
    {
        var engine = typeof(ServerNode).Assembly;
        var business = typeof(TGame.Profile.ProfileRequest).Assembly;
        if (engine.GetReferencedAssemblies().Any(reference => reference.Name == business.GetName().Name))
        {
            throw new Exception("Engine must not reference business Shared.");
        }

        if (business.GetReferencedAssemblies().Any(reference => reference.Name == engine.GetName().Name))
        {
            throw new Exception("Business Shared must not reference the server engine.");
        }

        System.Type[] engineTypes = [typeof(Frame), typeof(ServerLink), typeof(ProcessType), typeof(ServerGroup), typeof(ServerConfiguration),
            typeof(ServerProcess), typeof(IdText), typeof(ServerRunFiles), typeof(ServerLogEvents),
            typeof(ServerLogFields), typeof(TGame.Logging.LogEventJson)];
        foreach (var type in engineTypes)
        {
            if (type.Assembly != engine)
            {
                throw new Exception($"{type.Name} must belong to the engine assembly.");
            }
        }

        foreach (var dependency in Frame.Descriptor.File.Dependencies)
        {
            if (dependency.Package.StartsWith("tgame.", StringComparison.Ordinal))
            {
                throw new Exception($"Transport must not depend on application protocol {dependency.Name}.");
            }
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        await CheckReplyCorrelationAsync(stop);
        await CheckInvalidMessagesAsync(stop);
        await CheckCancellationAndCloseAsync(stop);
        await CheckCloseDuringWriteAsync(stop);
        await CheckTimeoutAsync(stop);
        await CheckBlockedWriteTimeoutAsync(stop);
        await CheckInboundPressureAsync(stop);
        Console.WriteLine("PASS RPC correlation, invalid envelopes, cancellation, timeout and disconnect.");
    }

    private async Task CheckReplyCorrelationAsync(CancellationToken stop)
    {
        var stream = new FrameStream();
        var link = CreateLink(stream);
        var firstId = services.Ids.GenId();
        var secondId = services.Ids.GenId();
        var first = link.CallAsync<StringValue>(new Empty(), firstId, stop);
        var second = link.CallAsync<Int32Value>(new Empty(), secondId, stop);
        await stream.Output.Reader.ReadAsync(stop);
        await stream.Output.Reader.ReadAsync(stop);

        await ThrowsAsync<InvalidDataException>(() => link.CallAsync<StringValue>(new Empty(), firstId, stop));

        link.Receive(RpcFrames.Reply(new Empty(), services.Ids.GenId()).Reply);
        if (first.IsCompleted || second.IsCompleted)
        {
            throw new Exception("An unmatched reply completed another request.");
        }

        link.Receive(RpcFrames.Reply(new Int32Value { Value = 42 }, secondId).Reply);
        if ((await second).Value != 42 || first.IsCompleted)
        {
            throw new Exception("Out-of-order RPC replies were delivered to the wrong caller.");
        }

        link.Receive(RpcFrames.Reply(new StringValue { Value = firstId }, firstId).Reply);
        if ((await first).Value != firstId)
        {
            throw new Exception("The first RPC lost its reply.");
        }

        var wrongType = link.CallAsync<StringValue>(new Empty(), firstId, stop);
        await stream.Output.Reader.ReadAsync(stop);
        link.Receive(RpcFrames.Reply(new Empty(), firstId).Reply);
        await ThrowsAsync<InvalidDataException>(() => wrongType);
    }

    private async Task CheckInvalidMessagesAsync(CancellationToken stop)
    {
        var stream = new FrameStream();
        var link = CreateLink(stream);
        var requestId = services.Ids.GenId();
        RpcRequest[] invalidRequests =
        [
            new() { RequestId = requestId },
            new() { Payload = Any.Pack(new Empty()) },
            new() { RequestId = requestId, Payload = new Any() }
        ];
        foreach (var request in invalidRequests)
        {
            await ThrowsAsync<InvalidDataException>(() => link.CallAsync(request, stop));
            await ThrowsAsync<InvalidDataException>(() =>
            {
                link.Receive(new RpcReply { RequestId = request.RequestId, Payload = request.Payload });
                return Task.CompletedTask;
            });
        }

        if (stream.Output.Reader.TryRead(out _))
        {
            throw new Exception("An invalid RPC envelope was sent to the peer.");
        }
    }

    private async Task CheckCancellationAndCloseAsync(CancellationToken stop)
    {
        var stream = new FrameStream();
        var link = CreateLink(stream);
        var requestId = services.Ids.GenId();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var pending = link.CallAsync<Empty>(new Empty(), requestId, cancelled.Token);
        await stream.Output.Reader.ReadAsync(stop);

        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => pending);
        await ExpectCancelAsync(stream, requestId, stop);
        link.Receive(RpcFrames.Reply(new Empty(), requestId).Reply);

        var next = link.CallAsync<Empty>(new Empty(), requestId, stop);
        await stream.Output.Reader.ReadAsync(stop);
        link.Close();
        await ThrowsAsync<IOException>(() => next);
        await ThrowsAsync<IOException>(() => link.CallAsync<Empty>(new Empty(), services.Ids.GenId(), stop));
    }

    private async Task CheckCloseDuringWriteAsync(CancellationToken stop)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new FrameStream { BeforeWrite = release.Task };
        var link = CreateLink(stream);
        var writing = link.CallAsync<Empty>(new Empty(), services.Ids.GenId(), stop);
        var queued = link.CallAsync<Empty>(new Empty(), services.Ids.GenId(), stop);

        link.Close();
        await ThrowsAsync<IOException>(() => writing);
        await ThrowsAsync<IOException>(() => queued);
        release.SetResult();
        if (stream.Output.Reader.TryPeek(out _))
        {
            throw new Exception("A blocked RPC was written after disconnect.");
        }
    }

    private async Task CheckTimeoutAsync(CancellationToken stop)
    {
        var stream = new FrameStream();
        var link = CreateLink(stream);
        var requestId = services.Ids.GenId();
        var pending = link.CallAsync<Empty>(new Empty(), requestId, stop, timeout: TimeSpan.FromMilliseconds(25));
        await stream.Output.Reader.ReadAsync(stop);
        await ThrowsAsync<TimeoutException>(() => pending);
        await ExpectCancelAsync(stream, requestId, stop);
        link.Receive(RpcFrames.Reply(new Empty(), requestId).Reply);

        var retry = link.CallAsync<Empty>(new Empty(), requestId, stop);
        await stream.Output.Reader.ReadAsync(stop);
        link.Receive(RpcFrames.Reply(new Empty(), requestId).Reply);
        await retry;
    }

    private async Task CheckBlockedWriteTimeoutAsync(CancellationToken stop)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new FrameStream { BeforeWrite = release.Task };
        var link = CreateLink(stream);
        var writingId = services.Ids.GenId();
        var queuedId = services.Ids.GenId();
        var timeout = TimeSpan.FromMilliseconds(75);
        var guard = TimeSpan.FromSeconds(1);
        var writing = link.CallAsync<Empty>(new Empty(), writingId, stop, timeout);
        var queued = link.CallAsync<Empty>(new Empty(), queuedId, stop, timeout);
        try
        {
            // 分开覆盖已经交给 gRPC 的写入和仍在等写锁的请求。
            await Task.WhenAll(ThrowsAsync<TimeoutException>(() => writing),
                ThrowsAsync<TimeoutException>(() => queued)).WaitAsync(guard, stop);
            if (stream.Output.Reader.TryPeek(out _))
            {
                throw new Exception("Blocked transport unexpectedly accepted a frame.");
            }

            release.TrySetResult();
            // 已进入可取消写入的请求和仍在等写锁的请求都不能迟到，原 ID 均能重试。
            foreach (var retryId in new[] { writingId, queuedId })
            {
                var retry = link.CallAsync<Empty>(new StringValue { Value = retryId }, retryId, stop);
                var request = await stream.Output.Reader.ReadAsync(stop);
                if (request.Request?.RequestId != retryId || request.Request.Payload.Unpack<StringValue>().Value != retryId)
                {
                    throw new Exception("A blocked RPC timeout left a stale transport write.");
                }

                link.Receive(RpcFrames.Reply(new Empty(), retryId).Reply);
                await retry.WaitAsync(guard, stop);
            }

            if (stream.Output.Reader.TryPeek(out _))
            {
                throw new Exception("A timed-out RPC or its cancel reached the transport after retry.");
            }
        }
        finally
        {
            link.Close();
            release.TrySetResult();
            await link.Drained.WaitAsync(guard, stop);
        }
    }

    private async Task CheckInboundPressureAsync(CancellationToken stop)
    {
        var node = services.CreateNode(new ServerProcess(ProcessType.RouterSvr, 1), TestNodes.LoadConfiguration());
        var peer = ServerProcess.FormatName(nameof(ProcessType.SceneSvr), 1);
        node.Methods.Bind<Empty, Empty>(async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Empty();
        }, ordered: true);
        node.Methods.Bind<StringValue, Empty>((_, _, _) => Task.FromResult(new Empty()), ordered: true);

        var stream = new FrameStream();
        stream.Input.Writer.TryWrite(TestNodes.Hello(peer));
        var running = node.RunLinkAsync(peer, services.Ids.GenId(), stream, stream, stop);
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(stop);
        guard.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var ids = new List<string>();
            for (var i = 0; i < PeerLink.MaxInFlight; ++i)
            {
                var id = services.Ids.GenId();
                ids.Add(id);
                stream.Input.Writer.TryWrite(RpcFrames.Request(new Empty(), id));
            }

            var overflow = services.Ids.GenId();
            stream.Input.Writer.TryWrite(RpcFrames.Request(new Empty(), overflow));
            var rejected = await stream.Output.Reader.ReadAsync(guard.Token);
            if (rejected.Reply?.RequestId != overflow ||
                rejected.Reply.Error?.StatusCode != (int)Grpc.Core.StatusCode.ResourceExhausted)
            {
                throw new Exception("Inbound overload did not reject only the excess request.");
            }

            var outgoing = node.CallPeerAsync<Empty>(peer, new Empty(), guard.Token);
            var request = await stream.Output.Reader.ReadAsync(guard.Token);
            stream.Input.Writer.TryWrite(RpcFrames.Reply(new Empty(), request.Request.RequestId));
            await outgoing.WaitAsync(guard.Token);

            foreach (var id in ids)
            {
                stream.Input.Writer.TryWrite(new Frame { Cancel = id });
            }

            // 等到至少一个槽位回收，随后用同一有序队列的响应确认此前处理均已退出。
            while (true)
            {
                guard.Token.ThrowIfCancellationRequested();
                var probe = services.Ids.GenId();
                stream.Input.Writer.TryWrite(RpcFrames.Request(new StringValue(), probe));
                var frame = await stream.Output.Reader.ReadAsync(guard.Token);
                if (frame.Reply?.RequestId != probe)
                {
                    throw new Exception("A peer-cancelled handler emitted a reply.");
                }

                if (frame.Reply.Error?.StatusCode != (int)Grpc.Core.StatusCode.ResourceExhausted)
                {
                    PeerLink.ReadReply<Empty>(frame.Reply);
                    break;
                }

                await Task.Yield();
            }
        }
        finally
        {
            stream.Input.Writer.TryComplete();
            await running.WaitAsync(guard.Token);
        }
    }

    private static async Task ExpectCancelAsync(FrameStream stream, string requestId, CancellationToken stop)
    {
        var cancel = await stream.Output.Reader.ReadAsync(stop);
        if (cancel.BodyCase != Frame.BodyOneofCase.Cancel || cancel.Cancel != requestId)
        {
            throw new Exception("Expected a cancel frame for the completed local wait.");
        }
    }

    private PeerLink CreateLink(FrameStream stream) =>
        new(nameof(ProcessType.LoginSvr), ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), services.Ids.GenId(), stream, services.Log);

    private static async Task ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }

        throw new Exception($"Expected {typeof(TException).Name}.");
    }
}
