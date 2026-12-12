using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class MarketPanel
{
    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public string Owner { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public EventCallback AssetsChanged { get; set; }
    private sealed record Order(string Id, string Maker, string Item, int Quantity, int Price, string Currency, string Stage, bool Wanted);
    private bool wanted;
    private IEnumerable<string> Options => names.Select(pair => pair.Key).Where(id => id != currency && (wanted || Balance(id) > 0));
    private bool CanList => item.Length > 0 && quantity > 0 && price > 0 &&
        (wanted ? price <= Balance(currency) : quantity <= Balance(item));
    private static readonly Dictionary<string,string> Tabs = new() { ["browse"] = "交易大厅", ["mine"] = "我的订单", ["pending"] = "待结算" };
    private readonly List<Order> rows = [];
    private readonly Dictionary<string,long> quantities = [];
    private JsonObject names = [];
    private JsonObject? pending;
    private string item = "", currency = "", view = "browse", cursor = "", notice = "";
    private int quantity = 1, price = 1;
    private bool busy, open;

    private string Name(string key) => names[key]?.ToString() ?? key;
    private long Balance(string key) => quantities.GetValueOrDefault(key);
    private static string StageName(string stage) => stage switch
    {
        "Escrow" => "托管中", "Open" => "在售", "Charging" => "扣款中", "Delivering" => "交货中",
        "Paying" => "付款给卖家", "Sold" => "已成交", "Returning" => "退回中", "Cancelled" => "已撤单",
        "Rejected" => "托管失败", _ => stage
    };

    private async Task ToggleAsync()
    {
        open = !open;
        if (open)
        {
            await ShowAsync(view);
        }
    }

    private Task ShowAsync(string tab) => RunAsync(async () =>
    {
        await PageAsync(tab, "");
        await ReadStockAsync();
    });

    private async Task ReadStockAsync()
    {
        var reply = await Main.CallAsync("inventory", new(), Stop);
        var inventory = reply["inventory"];
        if (Wire.Text(inventory,"baseId") != Owner)
        {
            throw new InvalidDataException("背包归属已改变。");
        }
        names = reply["catalog"]!["names"]!.AsObject();
        quantities.Clear();
        foreach (var stack in inventory!["items"]!.AsArray())
        {
            quantities[Wire.Text(stack,"itemId")] = stack!["quantity"]!.GetValue<long>();
        }
    }

    private Task NextAsync() => RunAsync(() => PageAsync(view,cursor));

    private async Task PageAsync(string tab,string after)
    {
        var reply = await Main.CallAsync("market", new() { ["action"] = tab, ["cursor"] = after }, Stop);
        view = tab;
        currency = Wire.Text(reply,"currency");
        cursor = reply["cursor"]!.ToString();
        if (after.Length == 0)
        {
            rows.Clear();
        }
        foreach (var row in reply["orders"]!.AsArray())
        {
            var request = row!["wanted"]!.GetValue<bool>();
            rows.Add(new Order(Wire.Text(row, "id"), Wire.Text(row, request ? "buyer" : "seller"), Wire.Text(row, "item"),
                row["quantity"]!.GetValue<int>(), row["price"]!.GetValue<int>(), Wire.Text(row, "currency"), Wire.Text(row, "stage"), request));
        }
    }

    private Task ListAsync() => SubmitAsync(new()
    {
        ["action"] = wanted ? "request" : "list", ["item"] = item, ["quantity"] = quantity, ["price"] = price
    });
    private Task OrderAsync(string action, Order row) => SubmitAsync(new() { ["action"] = action, ["orderId"] = row.Id });

    private Task SubmitAsync(JsonObject command)
    {
        if (pending != null)
        {
            notice = "请先按原请求重试，以确认上一笔操作。";
            return Task.CompletedTask;
        }
        command["requestId"] = Guid.NewGuid().ToString("N");
        pending = command;
        return RetryAsync();
    }

    private Task RetryAsync() => RunAsync(async () =>
    {
        var result = await Main.CallAsync("market", pending!.DeepClone().AsObject(), Stop);
        pending = null;
        var receipt = result["orders"]!.AsArray().Single();
        notice = StageName(Wire.Text(receipt,"stage")) + " · " + Wire.Text(receipt,"id");
        await PageAsync(view,"");
        await ReadStockAsync();
        await AssetsChanged.InvokeAsync();
    }, resolving: true);

    private Task WelcomeAsync() => RunAsync(async () =>
    {
        await Main.CallAsync("mailbox", new() { ["action"] = "list" }, Stop);
        await Main.CallAsync("mailbox", new() { ["action"] = "claim", ["mailId"] = "welcome/" + Owner }, Stop);
        await ReadStockAsync();
        await AssetsChanged.InvokeAsync();
        notice = "欢迎礼已领取。";
    });

    private async Task RunAsync(Func<Task> action, bool resolving = false)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        notice = "";
        try
        {
            await action();
        }
        catch (GateRejectedException error)
        {
            notice = "交易所：" + error.Message;
            if (resolving && error.Message is ("FailedPrecondition" or "AlreadyExists" or "PermissionDenied" or "InvalidArgument" or "NotFound"))
            {
                pending = null;
            }
        }
        catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or InvalidDataException)
        {
            notice = "连接中断，请重新查看订单或按原请求重试。";
        }
        finally
        {
            busy = false;
        }
    }
}
