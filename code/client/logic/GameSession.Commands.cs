using System.Net.WebSockets;
using System.Text.Json.Nodes;
using TGame.Client.Engine;

namespace TGame.Client;

public sealed partial class GameSession
{
    // 写请求串行提交。Gate 还不能确定结果时，保留完整参数，避免再次扣款或消耗物品。
    private sealed record Command(GateChannel Channel, string Operation, JsonObject Body);
    private Command? unconfirmed;

    public bool NeedsConfirmation => unconfirmed != null;

    private Task<JsonObject> WriteAsync(GateChannel channel, string operation, JsonObject body)
    {
        if (unconfirmed != null)
        {
            throw new InvalidDataException("请先在手册中确认上一笔操作。");
        }
        body["requestId"] = RequestId();
        return SendAsync(new Command(channel, operation, body));
    }

    private async Task<JsonObject> SendAsync(Command command)
    {
        try
        {
            return await command.Channel.CallAsync(command.Operation, command.Body.DeepClone().AsObject(), stop);
        }
        // 场景连接断开后还可在同一登录会话重领票据，重挂后沿用这次写入的请求号。
        catch (Exception error) when (error is WebSocketException or IOException or InvalidDataException ||
                                      error is GateRejectedException { Message: "Unavailable" or "DeadlineExceeded" or "Unknown" or "Internal" })
        {
            unconfirmed = command;
            throw;
        }
    }

    public Task ConfirmAsync()
    {
        var command = unconfirmed ?? throw new InvalidOperationException();
        unconfirmed = null;
        return SendAsync(command);
    }
}
