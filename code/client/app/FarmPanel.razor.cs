using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class FarmPanel : IDisposable
{
    private const int YardReadIntervalMs = 750;
    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter] public GateChannel? Channel { get; set; }
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public bool Open { get; set; }
    [Parameter] public EventCallback Close { get; set; }
    [Parameter] public EventCallback InventoryChanged { get; set; }

    private protected FarmLand? land;
    private protected FarmView? view => land as FarmView;
    private protected JsonObject? pending;
    private protected string? error;
    private protected string cropId = "";
    private protected int plotNumber = 1;
    private int quantity = 1;
    private int jarQuantity = 1;
    private protected bool busy;
    private bool wasOpen;
    private bool needRead;
    private bool disposed;
    private long opening;
    private long refreshAt = long.MaxValue;
    private long receivedAt;
    private long SecondsUntil(long unixMs) => Math.Max(0, unixMs - view!.ServerNow - (Environment.TickCount64 - receivedAt) + 999) / 1000;
    private FarmPlot? Plot => land?.Plots.FirstOrDefault(p => p.Number == plotNumber);
    private FarmCrop? Crop => view?.Crops.FirstOrDefault(c => c.Id == cropId);
    private FarmJarRecipe? JarRecipe => view?.JarRecipes?.FirstOrDefault(r => r.Crop == cropId);

    protected override async Task OnParametersSetAsync()
    {
        if (wasOpen != Open)
        {
            opening++;
            wasOpen = Open;
            land = null;
            error = null;
            needRead = Open;
            refreshAt = long.MaxValue;
        }

        // 小院里的帮工会改变地块，复用场景快照节拍；原菜圃仍按换日刷新。
        var yardDue = Entry.IsYard && land is not null && pending is null && Environment.TickCount64 - receivedAt >= YardReadIntervalMs;
        if (Open && !busy && (needRead || yardDue || Environment.TickCount64 >= refreshAt))
        {
            await SendAsync("read");
        }
    }

    private protected async Task SendAsync(string action, string? recipe = null)
    {
        var channel = Channel;
        if (!Open || busy || disposed || channel?.Connected != true || Stop.IsCancellationRequested)
        {
            return;
        }
        if (Entry.IsYardGuest && action is not ("read" or "water" or "retry"))
        {
            return;
        }

        JsonObject body;
        if (action == "read")
        {
            body = new() { ["action"] = action, ["version"] = Entry.Version };
        }
        else if (action == "retry" && pending is not null)
        {
            body = pending;
        }
        else
        {
            if (pending is not null || land is null || !CanSubmit(action, recipe))
            {
                return;
            }

            body = new()
            {
                ["action"] = action, ["version"] = Entry.Version, ["expectedRevision"] = land.Revision,
                ["requestId"] = Guid.NewGuid().ToString("N")
            };
            if (action is "plant" or "water" or "harvest")
            {
                body["plot"] = plotNumber;
            }
            if (action is "buy" or "ship" or "plant" or "put-jar" or "ship-jar")
            {
                body["crop"] = cropId;
            }
            if (action is "buy" or "ship")
            {
                body["quantity"] = quantity;
            }
            if (action == "cook")
            {
                body["crop"] = recipe;
            }
            if (action == "ship-jar")
            {
                body["quantity"] = jarQuantity;
            }
            pending = body;
        }

        busy = true;
        needRead = false;
        error = null;
        var generation = opening;
        try
        {
            // Gate 将 JSON 挂到请求封装上；保留原始参数供未知结果原样确认。
            var result = await channel.CallAsync("farm", (JsonObject)body.DeepClone(), Stop);
            FarmLand? next = Entry.IsYardGuest
                ? result.Deserialize(FarmJson.Default.GuestFarmView)
                : result.Deserialize(FarmJson.Default.FarmView);
            if (next is null ||
                next.BaseId != (Entry.YardOwner ?? Entry.BaseId) ||
                next.SceneId != Entry.SceneId ||
                next.Version != Entry.Version)
            {
                throw new InvalidDataException("菜圃回执与当前角色或场景不符。");
            }

            if (disposed || Stop.IsCancellationRequested)
            {
                return;
            }
            var wrote = action != "read";
            var newDay = land is not null && next.Day > land.Day;
            if (wrote)
            {
                pending = null;
            }
            if (generation == opening && Open && Channel == channel)
            {
                land = next;
                if (view is { } ownerFarm && Crop is null)
                {
                    cropId = ownerFarm.Crops.FirstOrDefault()?.Id ?? "";
                }
                if (Plot is null)
                {
                    plotNumber = next.Plots.FirstOrDefault()?.Number ?? 1;
                }
                var boundary = next.HasNextDay ? next.NextDayAt : long.MaxValue;
                if (view?.Furnace is { Ready: false, ReadyAt: > 0 } furnace)
                {
                    boundary = Math.Min(boundary, furnace.ReadyAt);
                }
                if (view?.Jar is { Ready: false } batch)
                {
                    boundary = Math.Min(boundary, batch.ReadyAt);
                }
                receivedAt = Environment.TickCount64;
                refreshAt = boundary == long.MaxValue
                    ? long.MaxValue
                    : receivedAt + Math.Max(1000, boundary - next.ServerNow);
                // 幂等重试可能返回原先的结果，再读一次最新的日历与库存。
                needRead = action == "retry";
            }
            if (!Entry.IsYardGuest && (wrote || newDay))
            {
                await InventoryChanged.InvokeAsync();
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (GateRejectedException ex) when (ex.Message is "InvalidArgument" or "OutOfRange" or
            "FailedPrecondition" or "Aborted" or "PermissionDenied" or "ResourceExhausted" or "NotFound" or "AlreadyExists")
        {
            var revoked = Entry.IsYardGuest && ex.Message == "PermissionDenied";
            if (action != "read" || revoked)
            {
                pending = null;
            }
            if (generation == opening)
            {
                land = null;
                refreshAt = long.MaxValue;
                needRead = Entry.IsYard && action != "read" && ex.Message == "Aborted";
                error = ex.Message switch
                {
                    "PermissionDenied" when revoked => "这座小院的访问权限已撤销，可返回主场景。",
                    "Aborted" when needRead => "田况已变化，正在重新查看。",
                    _ => $"操作被拒绝（{ex.Message}），请靠近菜圃并刷新。"
                };
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or WebSocketException or
            GateRejectedException or JsonException or InvalidOperationException)
        {
            if (generation == opening)
            {
                refreshAt = long.MaxValue;
                land = null;
                error = pending is null ? "未能读取菜圃，请刷新。" : "本次操作结果待确认。";
                if (Entry.IsYard && action == "read" && pending is null && ex is GateRejectedException { Message: "Unavailable" })
                {
                    refreshAt = Environment.TickCount64 + YardReadIntervalMs;
                    error = "田况暂时不可用，正在重连。";
                }
            }
        }
        finally
        {
            busy = false;
        }
    }

    private bool CanSubmit(string action, string? recipeId = null) => action switch
    {
        "cook" => view?.Meals?.Any(m => m.Recipe == recipeId && m.CanCook) == true,
        "build-coop" => view?.Coop is { Built: false } coop && coop.Wood >= coop.WoodCost && view.Coins >= coop.CoinCost,
        "feed-chicken" => view?.Coop is { Built: true, ReadyAt: 0, Feed: > 0 },
        "collect-egg" => view?.Coop is { Ready: true },
        "claim" => view is { StarterClaimed: false },
        "plant" => Plot is { Crop: "" } && Crop is { Seeds: > 0 },
        "water" => Plot is { Crop.Length: > 0, Watered: false, Ready: false },
        "harvest" => Plot is { Ready: true },
        "buy" => Crop is { } crop && quantity > 0 && (long)crop.BuyPrice * quantity <= view!.Coins,
        "ship" => Crop is { } crop && quantity > 0 && quantity <= crop.Produce,
        "put-jar" => view?.Jar is null && JarRecipe is not null && Crop is { Produce: > 0 },
        "collect-jar" => view?.Jar is { Ready: true },
        "light-furnace" => view?.Furnace is { ReadyAt: 0, OreCost: > 0 } furnace && furnace.Ore >= furnace.OreCost,
        "collect-bar" => view?.Furnace is { Ready: true },
        "forge-pickaxe" => view?.Pickaxe is { Owned: false, Cost: > 0 } pick && pick.Bars >= pick.Cost,
        "install-sprinkler" => view?.Sprinkler is { Installed: false, Cost: > 0 } kit && kit.Bars >= kit.Cost,
        "ship-jar" => JarRecipe is { } recipe && jarQuantity > 0 && jarQuantity <= recipe.Stock,
        _ => false
    };

    public void Dispose() => disposed = true;
}
