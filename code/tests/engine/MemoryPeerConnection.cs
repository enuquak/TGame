using TGame.Server.Engine;

// 两端共用同一对通道，各自执行真实的握手、接收循环和回包逻辑。
internal sealed class MemoryPeerConnection : IAsyncDisposable
{
    private readonly FrameStream outgoing = new();
    private readonly Task links;

    internal MemoryPeerConnection(ServerNode caller, long callerGeneration, ServerNode receiver,
        long receiverGeneration, string linkId, CancellationToken stop)
    {
        var incoming = new FrameStream { Input = outgoing.Output, Output = outgoing.Input };
        outgoing.Output.Writer.TryWrite(TestNodes.Hello(caller.Name));
        var accepted = receiver.RunLinkAsync(caller.Name, linkId, incoming, incoming, stop,
            replyToHello: true, generation: callerGeneration);
        var connected = caller.RunLinkAsync(receiver.Name, linkId, outgoing, outgoing, stop,
            generation: receiverGeneration);
        links = Task.WhenAll(accepted, connected);
    }

    public async ValueTask DisposeAsync()
    {
        outgoing.Input.Writer.TryComplete();
        outgoing.Output.Writer.TryComplete();
        await links.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
