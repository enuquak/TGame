using Microsoft.AspNetCore.Components;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace TGame.Client;

public partial class SceneView
{
    private const string ScenePath = "/play/scene";
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMilliseconds(250);
    private readonly CancellationTokenSource lifetime = new();
    private GateChannel? scene;
    private SceneSnapshot? snapshot;
    private Task polling = Task.CompletedTask;
    private string? sceneError;

    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter] public EventCallback OnLeave { get; set; }

    private double CameraX => Math.Round(snapshot!.Self.X / 12) * 12;
    private double CameraY => Math.Round(snapshot!.Self.Y / 10) * 10;
    private string TerrainStyle => FormattableString.Invariant($"--camera-x:{-CameraX};--camera-y:{-CameraY}");
    private static string Coord(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private string ActorStyle(SceneEntity entity) => FormattableString.Invariant(
        $"--offset-x:{entity.X - CameraX};--offset-y:{entity.Y - CameraY}");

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
                await Task.Delay(SnapshotInterval, lifetime.Token);
                var data = await scene!.CallAsync("snapshot", new(), lifetime.Token);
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
            sceneError = ex.Message;
            StateHasChanged();
        }
    }

    private static bool IsSceneError(Exception ex) => ex is IOException or InvalidDataException or
        WebSocketException or GateRejectedException or InvalidOperationException or JsonException or FormatException;

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        await polling;
        scene?.Dispose();
        lifetime.Dispose();
    }
}
