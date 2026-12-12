using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Grpc.Core;

namespace TGame.Server.Gate;

public sealed class GateWebSockets(IGatePlayerBackend backend, IMeterFactory meters, TimeProvider? timeProvider = null)
{
    private readonly GateMetrics metrics = new(meters.Create(GateMetrics.Name));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, GateMainSession> tickets = new(StringComparer.Ordinal);

    internal const string ClientPublishRoot = "build/publish/TGame.Client/debug/wwwroot";

    internal void MapPlayerHost(IApplicationBuilder app, string? publishedRoot)
    {
        // 脚本与控制台把仓库根目录用作 ContentRoot；只挂载客户端的发布产物。
        var environment = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>();
        var root = Path.GetFullPath(publishedRoot ?? ClientPublishRoot, environment.ContentRootPath);
        var published = File.Exists(Path.Combine(root, "index.html")) && File.Exists(Path.Combine(root, "_framework", "blazor.webassembly.js"));
        if (published)
        {
            var files = new PhysicalFileProvider(root);
            app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(files.Dispose);
            var types = new FileExtensionContentTypeProvider();
            types.Mappings[".dat"] = "application/octet-stream";
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files, ContentTypeProvider = types });
        }

        app.UseWebSockets();
        app.UseRouting();
        app.UseEndpoints(endpoints =>
        {
            if (!published)
            {
                endpoints.MapGet("/", () => Results.Text("请先发布客户端，再重启 GateSvr。", statusCode: StatusCodes.Status503ServiceUnavailable));
            }

            MapGateEndpoints(endpoints);
        });
    }

    public void MapGateEndpoints(IEndpointRouteBuilder endpoints)
    {
        string[] methods = [HttpMethods.Get, HttpMethods.Connect];
        endpoints.MapMethods(GateOperation.MainPath, methods, HandleMainAsync);
        endpoints.MapMethods(GateOperation.ScenePath, methods, HandleSceneAsync);
    }

    private async Task HandleMainAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var stop = context.RequestAborted;
        var sessionId = Guid.NewGuid();
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        try
        {
            var login = await backend.OpenLoginAsync(sessionId, stop);
            if (login.SessionId != sessionId)
            {
                throw new InvalidOperationException("Login 回执的会话 ID 不一致。");
            }

            var session = new GateMainSession(backend, login, tickets, clock);
            try
            {
                await GateWire.RunAsync(socket, session.HandleAsync, metrics, stop);
            }
            finally
            {
                await session.CloseAsync();
            }
        }
        catch (WebSocketException)
        {
            // 对端直接关闭传输时也走相同的回收路径。
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            await backend.CloseSessionAsync(sessionId, CancellationToken.None);
        }
    }

    private async Task HandleSceneAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        GateMainSession? session = null;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

        async Task<object> HandleAsync(GateWire.Request request, CancellationToken stop)
        {
            if (request.Op != GateOperation.Attach)
            {
                if (session == null)
                {
                    throw GateWire.WrongState();
                }

                return await session.SceneRequestAsync(request, connection);
            }

            var attach = request.Read<GateMainSession.Attach>();
            if (!tickets.TryGetValue(attach.Ticket, out var owner) || (session != null && session != owner))
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid ticket"));
            }

            var snapshot = await owner.AttachAsync(attach.Ticket, connection);
            session = owner;
            return snapshot;
        }

        try
        {
            await GateWire.RunAsync(socket, HandleAsync, metrics, connection.Token);
        }
        catch (WebSocketException)
        {
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested)
        {
        }
        finally
        {
            if (session != null)
            {
                await session.DetachAsync(connection);
            }
        }
    }
}
