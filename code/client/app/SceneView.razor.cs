using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace TGame.Client;

public partial class SceneView
{
    private const string ScenePath = "/play/scene";
    private static readonly TimeSpan InputInterval = TimeSpan.FromMilliseconds(100);
    private readonly CancellationTokenSource lifetime = new();
    private GateChannel? scene;
    private SceneSnapshot? snapshot;
    private IJSInProcessObjectReference? keyboard;
    private long sequence;
    private Task polling = Task.CompletedTask;
    private string? sceneError;

    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter] public EventCallback OnLeave { get; set; }

    private double CameraX => Math.Round(snapshot!.Self.X / 12) * 12;
    private double CameraY => Math.Round(snapshot!.Self.Y / 10) * 10;
    private string TerrainStyle => FormattableString.Invariant($"--camera-x:{-CameraX};--camera-y:{CameraY}");
    private static string Coord(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private string ActorStyle(SceneEntity entity) => FormattableString.Invariant(
        $"--offset-x:{entity.X - CameraX};--offset-y:{CameraY - entity.Y}");

    private static string Sprite(SceneEntity entity, bool self)
    {
        if (self)
        {
            return "ranger.png";
        }

        return entity.Kind.ToLowerInvariant() switch
        {
            "player" => "traveler.png",
            "landmark" or "portal" or "entrance" or "exit" => "arch.png",
            _ => "relic.png"
        };
    }

    protected override Task OnInitializedAsync() => ConnectAsync();

    private async Task RetryAsync()
    {
        if (sceneError is null)
        {
            return;
        }

        await polling;
        await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        sceneError = null;
        snapshot = null;
        scene?.Dispose();
        scene = new GateChannel(GateChannel.Endpoint(Navigation.Uri, ScenePath));
        try
        {
            var data = await scene.CallAsync("attach", new() { ["ticket"] = Entry.Ticket }, lifetime.Token);
            snapshot = SceneSnapshot.Read(data, Entry) ?? throw new InvalidDataException("场景首帧与入场回执不匹配。");
            Console.WriteLine($"Gate 场景已连接 scene={snapshot.SceneId} version={snapshot.Version} self={snapshot.Self.Id} x={Coord(snapshot.Self.X)} y={Coord(snapshot.Self.Y)}");
            keyboard = ((IJSInProcessRuntime)JS).Invoke<IJSInProcessObjectReference>("tgameKeyboard");
            polling = PollAsync();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            sceneError = ex.Message;
        }
    }

    private async Task PollAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await Task.Delay(InputInterval, lifetime.Token);
                var direction = keyboard!.Invoke<int>("read");
                var data = await ReadFrameAsync(direction);
                var next = SceneSnapshot.Read(data, Entry);
                if (next is not null)
                {
                    snapshot = next;
                    StateHasChanged();
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex) && !lifetime.IsCancellationRequested)
        {
            StopInput();
            sceneError = ex.Message;
            StateHasChanged();
        }
    }

    private Task<System.Text.Json.Nodes.JsonObject> ReadFrameAsync(int direction)
    {
        if (direction == 0)
        {
            return scene!.CallAsync("snapshot", new(), lifetime.Token);
        }

        var (dx, dy) = direction switch
        {
            1 => (0, 1),
            2 => (-1, 0),
            3 => (0, -1),
            4 => (1, 0),
            _ => throw new InvalidOperationException("未知的移动方向。")
        };
        return scene!.CallAsync("move", new()
        {
            ["dx"] = dx,
            ["dy"] = dy,
            ["sequence"] = ++sequence,
            ["version"] = Entry.Version
        }, lifetime.Token);
    }

    private void StopInput()
    {
        keyboard?.InvokeVoid("stop");
        keyboard?.Dispose();
        keyboard = null;
    }

    private static bool IsSceneError(Exception ex) => ex is IOException or InvalidDataException or
        WebSocketException or GateRejectedException or InvalidOperationException or JsonException or FormatException;

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        StopInput();
        await polling;
        scene?.Dispose();
        lifetime.Dispose();
    }
}
