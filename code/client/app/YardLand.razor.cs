using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class YardLand
{
    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter, EditorRequired] public GateChannel Channel { get; set; } = default!;
    [Parameter, EditorRequired] public SceneEntity Self { get; set; } = default!;
    [Parameter] public (int X, int Y) Facing { get; set; }
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public bool Open { get; set; }

    private sealed record Tile(int X, int Y, string Ground);
    private Tile[] tiles = [];
    private bool busy;
    private bool ready;
    private long revision;
    private string? message;
    private int X => (int)Self.X + Facing.X;
    private int Y => (int)Self.Y + Facing.Y;
    private Tile? Target => tiles.FirstOrDefault(t => t.X == X && t.Y == Y);
    private static string Cell(int x, int y) => FormattableString.Invariant($"--x:{x};--y:{y}");

    protected override Task OnInitializedAsync() => SendAsync("Inspect");

    private async Task SendAsync(string action)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        message = null;
        try
        {
            var data = await Channel.CallAsync("land", new JsonObject
            {
                ["version"] = Entry.Version, ["action"] = action, ["x"] = X, ["y"] = Y,
                ["revision"] = revision, ["requestId"] = Guid.NewGuid().ToString("N")
            }, Stop);
            if (Wire.Text(data, "owner") != Entry.YardOwner)
            {
                throw Wire.Missing("owner");
            }
            tiles = data["tiles"]!.AsArray().Select(t => new Tile(
                t!["x"]!.GetValue<int>(), t["y"]!.GetValue<int>(), Wire.Text(t, "ground"))).ToArray();
            revision = data["revision"]!.GetValue<long>();
            ready = true;
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is GateRejectedException or IOException or WebSocketException or TimeoutException)
        {
            message = error.Message switch
            {
                "Aborted" => "其他人刚刚改动了院子，请刷新。",
                "FailedPrecondition" => "请换一块院内空地。",
                "OutOfRange" => "走近一点再试。",
                _ => "操作未确认，请刷新院子。"
            };
        }
        finally
        {
            busy = false;
        }
    }
}
