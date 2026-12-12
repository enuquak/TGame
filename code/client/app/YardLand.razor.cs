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

    private sealed record Tile(int X, int Y, string Ground, string Crop, int Growth, bool Watered, long? ReadyAt);
    private sealed record Recipe(string Crop, string Product, string Name, int Days, long Stock);
    private sealed record Stock(string Id, string Name, int Days, long Seeds, long Produce);
    private sealed record Tower(Recipe Material, int Cost, int Radius);

    private Recipe[] recipes = [];
    private Tower? tower;
    private long now;
    private string calendar = "";
    private Stock[] crops = [];
    private string[] helpers = [];
    private string friend = "";
    private int capacity;
    private long nextRefresh;
    private Tile[] tiles = [];
    private bool busy;
    private bool canWork;
    private long revision;
    private string? message;
    private int X => (int)Self.X + Facing.X;
    private int Y => (int)Self.Y + Facing.Y;
    private Tile? Target => tiles.FirstOrDefault(t => t.X == X && t.Y == Y);
    private static string Cell(int x, int y) => FormattableString.Invariant($"--x:{x};--y:{y}");

    // 复用场景刷新节奏，切场后组件自然停止取数。
    protected override Task OnParametersSetAsync()
    {
        if (!Open || Environment.TickCount64 < nextRefresh)
        {
            return Task.CompletedTask;
        }
        return SendAsync("Inspect");
    }

    private async Task SendAsync(string action, string crop = "", string member = "")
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
                ["revision"] = revision, ["requestId"] = Guid.NewGuid().ToString("N"),
                ["crop"] = crop, ["member"] = member
            }, Stop);
            if (Wire.Text(data, "owner") != Entry.YardOwner)
            {
                throw Wire.Missing("owner");
            }
            tiles = data["tiles"]!.AsArray().Select(t => new Tile(
                t!["x"]!.GetValue<int>(), t["y"]!.GetValue<int>(), Wire.Text(t, "ground"),
                t["crop"]!.GetValue<string>(), t["growth"]!.GetValue<int>(), t["watered"]!.GetValue<bool>(),
                t["jar"]?["readyAt"]?.GetValue<long>())).ToArray();
            now = data["now"]!.GetValue<long>();
            calendar = Wire.Text(data, "calendar");
            recipes = data["recipes"]!.AsArray().Select(r => new Recipe(
                Wire.Text(r, "crop"), Wire.Text(r, "productItem"), Wire.Text(r, "productName"),
                r!["days"]!.GetValue<int>(), r["stock"]!.GetValue<long>())).ToArray();
            tower = null;
            if (data["tower"] is { } plan)
            {
                var material = recipes.Single(r => r.Product == Wire.Text(plan, "material"));
                tower = new Tower(material, plan["cost"]!.GetValue<int>(), plan["radius"]!.GetValue<int>());
            }
            crops = data["crops"]!.AsArray().Select(c => new Stock(Wire.Text(c, "crop"), Wire.Text(c, "name"),
                c!["days"]!.GetValue<int>(), c["seeds"]!.GetValue<long>(), c["produce"]!.GetValue<long>())).ToArray();
            helpers = data["helpers"]!.AsArray().Select(id => id!.GetValue<string>()).ToArray();
            capacity = data["capacity"]!.GetValue<int>();
            revision = data["revision"]!.GetValue<long>();
            canWork = data["canWork"]!.GetValue<bool>();
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is GateRejectedException or IOException or WebSocketException or TimeoutException)
        {
            if (error is GateRejectedException { Message: "PermissionDenied" })
            {
                canWork = false;
                tiles = [];
            }
            message = error.Message switch
            {
                "PermissionDenied" => "请确认好友关系和共耕权限。",
                "InvalidArgument" => "请检查好友角色编号。",
                "ResourceExhausted" => "共耕成员已满。",
                "Aborted" => "其他人刚刚改动了院子，请刷新。",
                "FailedPrecondition" => "请检查地块、材料和加工进度。",
                "OutOfRange" => "走近一点再试。",
                _ => "操作未确认，请刷新院子。"
            };
        }
        finally
        {
            nextRefresh = Environment.TickCount64 + 3000;
            busy = false;
        }
    }
}
