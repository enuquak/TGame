using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class DockPanel : IDisposable
{
    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter, EditorRequired] public DockMarkerView Marker { get; set; } = default!;
    [Parameter] public GateChannel? Channel { get; set; }
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public bool Open { get; set; }
    [Parameter] public EventCallback Close { get; set; }
    [Parameter] public EventCallback InventoryChanged { get; set; }

    private DockBoardView? view;
    private JsonObject? pending;
    private string? error;
    private bool busy;
    private bool disposed;
    private long seenRevision = -1;

    private static string StageLabel(string stage) => stage.ToLowerInvariant() switch
    {
        "ruined" => "筹备木料与工人补给",
        "frame" => "木料已齐，等待工人补给",
        "open" => "码头修缮物资已齐",
        _ => throw Wire.Missing("dock stage")
    };

    protected override async Task OnParametersSetAsync()
    {
        if (!Open)
        {
            seenRevision = -1;
            view = null;
            error = null;
            return;
        }
        if (!busy && pending is null && Marker.Revision > seenRevision)
        {
            await SendAsync(null);
        }
    }

    private Task GiveAsync(DockMaterialView material, int quantity)
    {
        if (busy || !Open || pending is not null || quantity < 1 || quantity > material.Required - material.Delivered)
        {
            return Task.CompletedTask;
        }
        pending = new JsonObject
        {
            ["version"] = Entry.Version, ["action"] = "give", ["itemId"] = material.ItemId,
            ["quantity"] = quantity, ["requestId"] = Guid.NewGuid().ToString("N")
        };
        return SendAsync(pending);
    }

    private async Task SendAsync(JsonObject? command)
    {
        var channel = Channel;
        if (busy || !Open || disposed || Stop.IsCancellationRequested || channel?.Connected != true)
        {
            return;
        }

        busy = true;
        error = null;
        seenRevision = Marker.Revision;
        var body = command ?? new JsonObject { ["action"] = "read", ["version"] = Entry.Version };
        try
        {
            var reply = await channel.CallAsync("dock", (JsonObject)body.DeepClone(), Stop);
            var next = reply.Deserialize(DockJson.Default.DockBoardView) ?? throw Wire.Missing("dock");
            if (next.BaseId != Entry.BaseId ||
                next.SceneId != Entry.SceneId ||
                next.Version != Entry.Version ||
                (command is not null && next.RequestId != Wire.Text(command, "requestId")))
            {
                throw new InvalidDataException("码头交物回执与当前访问不符。");
            }

            if (!disposed && Open && Channel == channel)
            {
                view = next;
                seenRevision = next.Revision;
            }
            if (command is not null)
            {
                pending = null;
                if (!disposed)
                {
                    await InventoryChanged.InvokeAsync();
                }
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (GateRejectedException ex) when (ex.Message is "InvalidArgument" or "FailedPrecondition" or
            "OutOfRange" or "ResourceExhausted" or "AlreadyExists" or "Aborted" or "PermissionDenied" or "NotFound")
        {
            pending = null;
            error = ex.Message switch
            {
                "ResourceExhausted" => "物资不足或这一项已交齐。",
                "OutOfRange" => "请走近码头收集板。",
                _ => "这次交物未获确认，请查看最新清单。"
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or WebSocketException or GateRejectedException or InvalidOperationException)
        {
            error = command is null ? "暂时读不到码头清单。" : "交物回执未到，可用原请求确认。";
        }
        finally
        {
            busy = false;
        }
    }

    public void Dispose() => disposed = true;
}
