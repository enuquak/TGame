using System.Collections.Concurrent;
using System.Net.WebSockets;
using Grpc.Core;

namespace TGame.Server.Gate;

public sealed class GateWebSockets(IGatePlayerBackend backend, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, GateMainSession> tickets = new(StringComparer.Ordinal);

    // 宿主在路由之前启用 UseWebSockets，并在 GateSvr 上映射此实例。
    public void MapGateEndpoints(IEndpointRouteBuilder endpoints)
    {
        string[] methods = [HttpMethods.Get, HttpMethods.Connect];
        endpoints.MapMethods("/play/main", methods, HandleMainAsync);
        endpoints.MapMethods("/play/scene", methods, HandleSceneAsync);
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
                await GateWire.RunAsync(socket, session.HandleAsync, stop);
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
            await GateWire.RunAsync(socket, HandleAsync, connection.Token);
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
