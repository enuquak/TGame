using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public abstract class RiverVisitPanel : ComponentBase
{
    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter, EditorRequired] public GateChannel? Channel { get; set; }
    [Parameter] public string Target { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public EventCallback InventoryChanged { get; set; }

    protected virtual bool InventoryChangedOnRead(JsonObject reply) => false;
    protected virtual long? History => null;
    protected abstract string Operation { get; }
    protected JsonObject? View { get; private set; }
    protected bool Busy { get; private set; }
    protected string? Message { get; private set; }
    private JsonObject? pending;
    private GateChannel? loaded;
    protected bool Locked => Busy || pending != null;

    protected override async Task OnParametersSetAsync()
    {
        if (!Busy && Channel?.Connected == true && loaded != Channel)
        {
            loaded = Channel;
            await SubmitAsync();
        }
    }

    protected async Task ActAsync(string action, string item = "")
    {
        if (Locked || View is null)
        {
            return;
        }
        pending = new JsonObject
        {
            ["action"] = action, ["item"] = item, ["day"] = View["day"]!.GetValue<long>(),
            ["requestId"] = Guid.NewGuid().ToString("N"), ["version"] = Entry.Version, ["target"] = Target
        };
        await SubmitAsync();
    }

    protected async Task SubmitAsync()
    {
        if (Busy || Channel?.Connected != true)
        {
            return;
        }
        Busy = true;
        try
        {
            var body = pending ?? new JsonObject { ["action"] = "read", ["target"] = Target, ["version"] = Entry.Version };
            if (pending == null && History is { } period)
            {
                body["history"] = period;
            }
            var reply = await Channel.CallAsync(Operation, (JsonObject)body.DeepClone(), Stop);
            if (Wire.Text(reply, "owner") != Entry.BaseId || Wire.Text(reply, "version") != Entry.Version)
            {
                throw new InvalidDataException("回执与当前入场不符。");
            }
            bool refreshBag = InventoryChangedOnRead(reply);
            View = reply;
            Message = null;
            if (pending != null || refreshBag)
            {
                pending = null;
                await InventoryChanged.InvokeAsync();
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (GateRejectedException ex) when (ex.Message is "FailedPrecondition" or "InvalidArgument" or
            "OutOfRange" or "AlreadyExists" or "Aborted" or "NotFound")
        {
            Message = View != null || pending != null ? "状态已变化，请刷新。" : null;
            pending = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or WebSocketException or
            GateRejectedException or InvalidOperationException or JsonException)
        {
            Message = pending == null ? "读取失败，请刷新。" : "结果待确认，请重试原操作。";
        }
        finally
        {
            Busy = false;
        }
    }
}
