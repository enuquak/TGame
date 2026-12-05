using System.Net.WebSockets;

namespace TGame.Server.Gate;

public sealed class GateWebSockets(IGatePlayerBackend backend)
{
    // 宿主在路由之前启用 UseWebSockets，并在 GateSvr 上映射此实例。
    public void MapGateEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/play/main", HandleMainAsync);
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

            var session = new GateMainSession(backend, login);
            await GateWire.RunAsync(socket, session.HandleAsync, stop);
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
}
