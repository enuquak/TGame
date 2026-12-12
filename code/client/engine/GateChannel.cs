using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace TGame.Client.Engine;

public sealed class GateChannel(Uri address) : IDisposable
{
    private const int MaxMessageBytes = 1024 * 1024;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(12);
    private readonly SemaphoreSlim calls = new(1, 1);
    private readonly ClientWebSocket socket = new();
    private readonly byte[] buffer = new byte[8192];

    public bool Connected => socket.State == WebSocketState.Open;

    public static Uri Endpoint(string page, string path)
    {
        var origin = new Uri(page);
        var target = origin;
        var configured = HttpUtility.ParseQueryString(origin.Query)["gate"];
        if (!string.IsNullOrEmpty(configured))
        {
            if (!Uri.TryCreate(configured, UriKind.Absolute, out target) ||
                target.Scheme is not ("http" or "https") ||
                !target.IsLoopback ||
                !string.IsNullOrEmpty(target.UserInfo))
            {
                throw new InvalidDataException("开发 Gate 地址须为本机 HTTP 或 HTTPS 地址。");
            }
        }

        var endpoint = new UriBuilder(target)
        {
            Scheme = target.Scheme == "https" ? "wss" : "ws",
            Port = target.Port,
            Path = path,
            Query = "",
            Fragment = ""
        };
        return endpoint.Uri;
    }

    // 场景采样和动作、主通道查询和切场都可能交错，每条连接同时只收发一对帧。
    public async Task<JsonObject> CallAsync(string op, JsonObject data, CancellationToken token)
    {
        await calls.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await ExchangeAsync(op, data, token).ConfigureAwait(false);
        }
        finally
        {
            calls.Release();
        }
    }

    private async Task<JsonObject> ExchangeAsync(string op, JsonObject data, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ReplyTimeout);
        var id = Guid.NewGuid().ToString("N");
        var request = new JsonObject { ["id"] = id, ["op"] = op, ["data"] = data };
        JsonObject reply;
        try
        {
            if (socket.State == WebSocketState.None)
            {
                await socket.ConnectAsync(address, deadline.Token).ConfigureAwait(false);
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(request, WireJson.Default.JsonObject);
            await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > MaxMessageBytes)
                {
                    throw new InvalidDataException("Gate 已断开或回报格式错误。");
                }

                message.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);

            message.Position = 0;
            reply = JsonNode.Parse(message)?.AsObject() ?? throw new InvalidDataException("Gate 回报为空。");
            if (reply["id"]?.GetValue<string>() != id || reply["ok"] is null)
            {
                throw new InvalidDataException("Gate 回报与请求不匹配。");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            socket.Abort();
            throw new IOException("等待 Gate 回报超时。");
        }
        catch
        {
            socket.Abort();
            throw;
        }

        if (!reply["ok"]!.GetValue<bool>())
        {
            throw new GateRejectedException(reply["error"]?.ToString() ?? "Gate 拒绝了请求。");
        }

        return reply["data"]?.AsObject() ?? throw new InvalidDataException("Gate 回报缺少数据。");
    }

    public void Dispose() => socket.Dispose();
}

public sealed class GateRejectedException(string message) : Exception(message);

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonObject))]
internal partial class WireJson : System.Text.Json.Serialization.JsonSerializerContext;
