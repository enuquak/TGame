using System.Net;
using System.Net.WebSockets;
using Grpc.Core;
using Grpc.Net.Client;
using TGame.Transport;

internal static class GateClientHostChecks
{
    internal static async Task RunAsync(Uri address, Uri peer, string root, CancellationToken stop)
    {
        using var internalHttp = new HttpClient
        {
            BaseAddress = peer, DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        foreach (var path in new[] { "/", "/_framework/blazor.webassembly.js", "/play/main", "/play/scene" })
        {
            using var response = await internalHttp.GetAsync(path, stop);
            if (response.Version != HttpVersion.Version20 || response.StatusCode != HttpStatusCode.NotFound)
            {
                throw new InvalidDataException($"内部 HTTP/2 端口不应提供 {path}。");
            }
        }

        // 由真实 LinkService 拒绝缺少握手身份的调用，区分可达的 RPC 与路由 404。
        using var channel = GrpcChannel.ForAddress(peer);
        using var link = new ServerLink.ServerLinkClient(channel).Connect(cancellationToken: stop);
        try
        {
            await link.RequestStream.CompleteAsync();
            await link.ResponseStream.MoveNext(stop);
            throw new InvalidDataException("内部 LinkService 应校验入站身份。");
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.InvalidArgument)
        {
        }

        using var http = new HttpClient { BaseAddress = address };
        using var externalLink = await http.PostAsync($"/{ServerLink.Descriptor.FullName}/Connect", null, stop);
        if (externalLink.StatusCode != HttpStatusCode.NotFound)
        {
            throw new InvalidDataException("浏览器端口不应映射 LinkService。");
        }

        using var home = await http.GetAsync("/", stop);
        var html = await home.Content.ReadAsStringAsync(stop);
        if (!home.IsSuccessStatusCode || home.Content.Headers.ContentType?.MediaType != "text/html" ||
            !html.Contains("_framework/blazor.webassembly.js", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Gate 首页缺少 Blazor 启动入口。");
        }

        var runtime = Directory.EnumerateFiles(Path.Combine(root, "_framework"), "dotnet.native*.wasm").Single();
        using var wasm = await http.GetAsync("_framework/" + Path.GetFileName(runtime), HttpCompletionOption.ResponseHeadersRead, stop);
        wasm.EnsureSuccessStatusCode();
        using var body = await wasm.Content.ReadAsStreamAsync(stop);
        var header = new byte[4];
        await body.ReadExactlyAsync(header, stop);
        if (wasm.Content.Headers.ContentType?.MediaType != "application/wasm" || !header.AsSpan().SequenceEqual("\0asm"u8))
        {
            throw new InvalidDataException("Gate 没有按 WASM 类型提供真实运行时。");
        }

        using var script = await http.GetAsync("_framework/blazor.webassembly.js", HttpCompletionOption.ResponseHeadersRead, stop);
        script.EnsureSuccessStatusCode();
        using var outside = await http.GetAsync("code/client/app/wwwroot/index.html", stop);
        if (outside.StatusCode != HttpStatusCode.NotFound)
        {
            throw new InvalidDataException("客户端发布目录之外的路径应返回 404。");
        }

        foreach (var path in new[] { "/play/main", "/play/scene" })
        {
            using var blocked = new ClientWebSocket();
            blocked.Options.HttpVersion = HttpVersion.Version20;
            blocked.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            blocked.Options.CollectHttpResponseDetails = true;
            try
            {
                await blocked.ConnectAsync(new UriBuilder(peer) { Scheme = "ws", Path = path }.Uri, internalHttp, stop);
                throw new InvalidDataException($"内部端口意外接受了 {path} WebSocket。");
            }
            catch (WebSocketException) when (blocked.HttpStatusCode == HttpStatusCode.NotFound)
            {
            }

            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = path }.Uri, stop);
            var reply = await GateWebSocketChecks.CallAsync(socket, "snapshot", new { }, stop);
            if (reply.GetProperty("error").GetString() != "FailedPrecondition")
            {
                throw new InvalidDataException($"未登录的 {path} 应返回协议错误。");
            }

            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop);
        }
    }
}
