using System.Diagnostics;
using System.Diagnostics.Metrics;
using TGame.Server.Gate;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

// 使用真实 Gate 双连接和内存进程间链路，不接触外部账号或存档。
internal sealed class SceneProbe : IDisposable
{
    private readonly ClientWebSocket main = new();
    private readonly ClientWebSocket scene = new();
    private string version = "";
    private long frame;
    private long sequence;

    internal static async Task RunAsync(Uri address, int players, int rounds, CancellationToken stop)
    {
        var bots = Enumerable.Range(0, players).Select(_ => new SceneProbe()).ToArray();
        try
        {
            // 建号不计入采样。分批入场，避免登录队列压力混入场景测量。
            for (int i = 0; i < bots.Length; i++)
            {
                await bots[i].EnterAsync(address, $"River{i}", stop);
            }
            await Task.WhenAll(bots.Select(bot => bot.SampleAsync(false, false, stop)));
            using var listener = new MeterListener();
            long wireFull = 0;
            long wireDelta = 0;
            listener.InstrumentPublished = (instrument, meter) =>
            {
                if (instrument.Meter.Name == GateMetrics.Name && instrument.Name == GateMetrics.ResponseBytes)
                {
                    meter.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, bytes, tags, _) =>
            {
                if (tags[0].Value is "delta")
                {
                    Interlocked.Add(ref wireDelta, bytes);
                }
                else if (tags[0].Value is "full")
                {
                    Interlocked.Add(ref wireFull, bytes);
                }
            });
            listener.Start();
            var full = new List<Sample>();
            var delta = new List<Sample>();
            for (int round = 0; round < rounds; round++)
            {
                var moving = round % 4 == 0;
                var samples = await Task.WhenAll(bots.Select(bot => bot.SampleAsync(true, moving, stop)));
                delta.AddRange(samples);
                // 同一批角色原地再读全量，作为字节数对照，同时建立下一轮基线。
                full.AddRange(await Task.WhenAll(bots.Select(bot => bot.SampleAsync(false, false, stop))));
            }

            Console.WriteLine($"players={players} rounds={rounds} samples={delta.Count} " +
                $"fullBytes={full.Sum(s => s.Bytes)} deltaBytes={delta.Sum(s => s.Bytes)} " +
                $"changedActors={delta.Sum(s => s.Entities)}");
            if (wireDelta <= delta.Sum(s => s.Bytes) || wireFull <= full.Sum(s => s.Bytes))
            {
                throw new InvalidDataException("Gate 消息字节数应包含所有采样数据和响应外层字段。");
            }
            Console.WriteLine($"gateFullBytes={wireFull} gateDeltaBytes={wireDelta}");
            var latency = delta.Select(s => s.Milliseconds).Order().ToArray();
            double Percentile(double fraction) => latency[(int)Math.Ceiling(latency.Length * fraction) - 1];
            Console.WriteLine($"sceneMs p50={Percentile(.5):F2} p95={Percentile(.95):F2} p99={Percentile(.99):F2}");
            await Task.WhenAll(bots.Select(bot => bot.main.CloseAsync(WebSocketCloseStatus.NormalClosure, null, stop)));
        }
        finally
        {
            foreach (var bot in bots)
            {
                bot.Dispose();
            }
        }
    }

    private async Task EnterAsync(Uri address, string name, CancellationToken stop)
    {
        var password = Guid.NewGuid().ToString("N");
        var endpoint = new UriBuilder(address) { Scheme = "ws", Path = "/play/main" };
        await main.ConnectAsync(endpoint.Uri, stop);
        await CallAsync(main, "register", new { name, password, requestId = name }, stop);
        await CallAsync(main, "login", new { name, password }, stop);
        var role = await CallAsync(main, "createRole", new { name, requestId = name }, stop);
        var entry = await CallAsync(main, "selectRole", new { id = role.GetProperty("id") }, stop);
        version = entry.GetProperty("version").GetString()!;
        endpoint.Path = "/play/scene";
        await scene.ConnectAsync(endpoint.Uri, stop);
        var first = await CallAsync(scene, "attach", new { ticket = entry.GetProperty("ticket") }, stop);
        frame = first.GetProperty("frame").GetInt64();
    }

    private readonly record struct Sample(int Bytes, int Entities, double Milliseconds);

    private async Task<Sample> SampleAsync(bool delta, bool moving, CancellationToken stop)
    {
        var afterFrame = delta ? frame : 0;
        var start = Stopwatch.GetTimestamp();
        JsonElement data;
        if (moving)
        {
            var dx = sequence % 2 == 0 ? 1 : -1;
            sequence++;
            data = await CallAsync(scene, "move", new { dx, dy = 0, version, sequence, afterFrame }, stop);
        }
        else
        {
            data = await CallAsync(scene, "snapshot", new { afterFrame }, stop);
        }
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (data.GetProperty("baseFrame").GetInt64() != afterFrame)
        {
            throw new InvalidDataException("采样期间丢失了视野基线。");
        }
        frame = data.GetProperty("frame").GetInt64();
        return new Sample(Encoding.UTF8.GetByteCount(data.GetRawText()), data.GetProperty("entities").GetArrayLength(),
            elapsed.TotalMilliseconds);
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket socket, string op, object data, CancellationToken stop)
    {
        var reply = await GateWebSocketChecks.CallAsync(socket, op, data, stop);
        if (!reply.GetProperty("ok").GetBoolean())
        {
            throw new InvalidDataException($"{op} 失败，{reply.GetProperty("error")}");
        }
        return reply.GetProperty("data");
    }

    public void Dispose()
    {
        scene.Dispose();
        main.Dispose();
    }
}
