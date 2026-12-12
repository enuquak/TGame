using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using TGame.Server.Engine;
using TGame.Server.Gate;

namespace TGame.Server;

internal static class ProcessHost
{
    internal static async Task<(string Peer, string? Browser)> StartAsync(WebApplication app, GateWebSockets? gate,
        string? publishedRoot = null, CancellationToken stop = default, IPAddress? peerAddress = null)
    {
        var options = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        var peer = Listen(options, HttpProtocols.Http2, peerAddress ?? IPAddress.Loopback);
        app.MapWhen(context => Matches(context, peer), branch =>
        {
            branch.UseRouting();
            branch.UseEndpoints(endpoints => endpoints.MapGrpcService<LinkService>());
        });

        ListenOptions? browser = null;
        if (gate != null)
        {
            browser = Listen(options, HttpProtocols.Http1, IPAddress.Loopback);
            app.MapWhen(context => Matches(context, browser),
                branch => gate.MapPlayerHost(branch, publishedRoot));
        }

        await app.StartAsync(stop);
        return (Address(peer), browser == null ? null : Address(browser));
    }

    // 不同网卡可能分配到相同端口，必须同时核对本地 IP。
    private static bool Matches(HttpContext context, ListenOptions endpoint) =>
        context.Connection.LocalPort == endpoint.IPEndPoint!.Port &&
        endpoint.IPEndPoint.Address.Equals(context.Connection.LocalIpAddress);

    private static ListenOptions Listen(KestrelServerOptions options, HttpProtocols protocols, IPAddress address)
    {
        ListenOptions? endpoint = null;
        options.Listen(address, 0, listen =>
        {
            listen.Protocols = protocols;
            endpoint = listen;
        });
        return endpoint!;
    }

    private static string Address(ListenOptions listener)
    {
        // Kestrel 在 StartAsync 完成前把动态端口写回对应的 ListenOptions。
        if (listener.IPEndPoint is not { Port: > 0 } bound)
        {
            throw new InvalidOperationException("Kestrel 未返回实际监听地址。");
        }

        return $"http://{bound}";
    }
}
