using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class GuildPanel
{
    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public string Owner { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }

    private JsonObject? mine;
    private JsonObject? found;
    private string name = "";
    private string draft = "";
    private string notice = "";
    private string scope = "";
    private JsonArray messages = [];
    private bool busy;
    private string? error;
    private string Leader => mine?["leader"]?.ToString() ?? "";
    private static string Id(JsonObject value) => value["guildId"]?.GetValue<string>() ?? throw Wire.Missing("guildId");

    protected override Task OnInitializedAsync() => RefreshAsync();

    private Task RefreshAsync() => RunAsync(ReadMineAsync);

    private async Task ReadMineAsync()
    {
        var current = await Main.CallAsync("guild", new() { ["action"] = "mine" }, Stop);
        if (mine == null || Id(current) != Id(mine))
        {
            ClearChannel();
            notice = "";
        }
        mine = current;
    }

    private Task ActAsync(string action, string guild = "", string target = "") => RunAsync(async () =>
    {
        var data = new JsonObject { ["action"] = action, ["name"] = name, ["guildId"] = guild,
            ["target"] = target, ["requestId"] = Guid.NewGuid().ToString("N") };
        if (action == "postNotice")
        {
            data["notice"] = notice;
        }
        var result = await Main.CallAsync("guild", data, Stop);
        if (action == "postNotice")
        {
            notice = "";
        }
        if (action == "find")
        {
            found = result;
            return;
        }
        found = null;
        await ReadMineAsync();
    });

    private Task ChannelAsync(bool send) => RunAsync(async () =>
    {
        if (send)
        {
            await Main.CallAsync("chat", new() { ["action"] = "send", ["channel"] = "guild", ["scope"] = scope,
                ["requestId"] = Guid.NewGuid().ToString("N"), ["text"] = draft }, Stop);
            draft = "";
        }
        var list = await Main.CallAsync("chat", new() { ["action"] = "list", ["channel"] = "guild" }, Stop);
        scope = Wire.Text(list, "scope");
        messages = list["messages"]?.AsArray() ?? throw Wire.Missing("messages");
    });

    private void ClearChannel()
    {
        scope = "";
        messages = [];
        draft = "";
    }

    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        error = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is GateRejectedException or IOException or InvalidDataException or WebSocketException or JsonException)
        {
            ClearChannel();
            mine = null;
            found = null;
            error = ex.Message;
        }
        finally
        {
            busy = false;
        }
    }
}
