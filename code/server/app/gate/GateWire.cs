using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed class GateMetrics(Meter meter)
{
    internal const string Name = "TGame.Gate";
    internal const string ResponseBytes = "gate.response.bytes";
    internal Histogram<long> Bytes { get; } = meter.CreateHistogram<long>(ResponseBytes, "By");
    internal Histogram<double> Duration { get; } = meter.CreateHistogram<double>("gate.request.duration", "ms");
}

internal static class GateOperation
{
    internal const string Register = "register";
    internal const string Login = "login";
    internal const string CreateRole = "createRole";
    internal const string SelectRole = "selectRole";
    internal const string EnterDungeon = "enterDungeon";
    internal const string EnterYard = "enterYard";
    internal const string ExitDungeon = "exitDungeon";
    internal const string Attach = "attach";
    internal const string Snapshot = "snapshot";
    internal const string HarvestFair = "harvestFair";
    internal const string Guide = "guide";
    internal const string Farm = "farm";
    internal const string Land = "land";
    internal const string Dock = "dock";
    internal const string WorldBlocks = "worldBlocks";
    internal const string RetryWave = "retryWave";
    internal const string Move = "move";
    internal const string Inventory = "inventory";
    internal const string Friends = "friends";
    internal const string Chat = "chat";
    internal const string Activities = "activities";
    internal const string Mailbox = "mailbox";
    internal const string Guild = "guild";
    internal const string Market = "market";
    internal const string Quests = "quests";
    internal const string Interact = "interact";
    internal const string Story = "story";
    internal const string StoryChoice = "storyChoice";
    internal const string Attack = "attack";
}

internal static class GateWire
{
    private const int MaxMessageBytes = 16 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter() }
    };

    internal sealed record Request(JsonElement Id, string Op, JsonElement Data)
    {
        internal T Read<T>() where T : class => Data.Deserialize<T>(Json) ?? throw Invalid();
    }

    internal static RpcException Invalid() => new(new Status(StatusCode.InvalidArgument, "Invalid request"));
    internal static RpcException WrongState() => new(new Status(StatusCode.FailedPrecondition, "Invalid session state"));

    internal static string Required(string value)
    {
        return !string.IsNullOrWhiteSpace(value) ? value : throw Invalid();
    }

    internal static async Task RunAsync(WebSocket socket, Func<Request, CancellationToken, Task<object>> handle,
        GateMetrics metrics, CancellationToken stop)
    {
        var buffer = new byte[MaxMessageBytes + 1];
        while (socket.State == WebSocketState.Open)
        {
            var length = 0;
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(length), stop);
                if (frame.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop);
                    return;
                }

                length += frame.Count;
                if (frame.MessageType != WebSocketMessageType.Text || length > MaxMessageBytes)
                {
                    var status = length > MaxMessageBytes ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.InvalidMessageType;
                    await socket.CloseOutputAsync(status, null, stop);
                    return;
                }
            }
            while (!frame.EndOfMessage);

            var start = Stopwatch.GetTimestamp();
            var kind = "rejected";
            object reply;
            JsonElement? id = null;
            try
            {
                var request = JsonSerializer.Deserialize<Request>(buffer.AsSpan(0, length), Json) ?? throw Invalid();
                if (request.Id.ValueKind != JsonValueKind.String &&
                    !(request.Id.ValueKind == JsonValueKind.Number && request.Id.TryGetInt64(out _)))
                {
                    throw Invalid();
                }

                id = request.Id;
                if (request.Data.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid();
                }

                var data = await handle(request, stop);
                reply = new { id, ok = true, data };
                // 指标不使用来自客户端的操作名、角色或请求号作为标签。
                kind = data switch
                {
                    GateSnapshot { BaseFrame: > 0 } => "delta",
                    GateSnapshot => "full",
                    _ => "other"
                };
            }
            catch (JsonException)
            {
                reply = new { id, ok = false, error = nameof(StatusCode.InvalidArgument) };
            }
            catch (RpcException error)
            {
                reply = new { id, ok = false, error = error.StatusCode.ToString() };
            }

            var response = JsonSerializer.SerializeToUtf8Bytes(reply, Json);
            var tag = new KeyValuePair<string, object?>("kind", kind);
            metrics.Bytes.Record(response.Length, tag);
            metrics.Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tag);
            await socket.SendAsync(response.AsMemory(), WebSocketMessageType.Text, true, stop);
        }
    }
}
