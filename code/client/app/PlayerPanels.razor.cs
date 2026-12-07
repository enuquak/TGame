using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class PlayerPanels
{
    private sealed record Stock(string Id, string Name, long Quantity);
    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public string Owner { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public bool CanVisitYard { get; set; }
    [Parameter] public EventCallback<string> VisitYard { get; set; }
    private List<Stock>? stock;
    private bool copperPickaxe;
    private ActivityPanel? activity;
    private bool loading;
    private string? error;

    internal string? ItemName(string id) => stock?.FirstOrDefault(item => item.Id == id)?.Name;

    protected override Task OnInitializedAsync()
    {
        questVisit = VisitVersion;
        return LoadAsync(false);
    }

    internal Task RefreshAsync() => LoadAsync(true);

    private async Task LoadAsync(bool refreshActivity)
    {
        loading = true;
        error = null;
        try
        {
            var reply = await Main.CallAsync("inventory", new(), Stop);
            var inventory = reply["inventory"];
            if (Wire.Text(inventory, "baseId") != Owner)
            {
                throw new InvalidDataException("收到其他角色的背包。");
            }

            var items = inventory!["items"]?.AsArray() ?? throw Wire.Missing("items");
            copperPickaxe = inventory["copperPickaxe"]?.GetValue<bool>() == true;
            var quantities = items.ToDictionary(item => Wire.Text(item, "itemId"), item => item!["quantity"]!.GetValue<long>());
            var catalog = reply["catalog"]?["names"]?.AsObject() ?? throw Wire.Missing("names");
            stock = catalog.Select(item => new Stock(item.Key, item.Value!.GetValue<string>(),
                quantities.GetValueOrDefault(item.Key))).ToList();
            await ReadQuestsAsync();
            if (refreshActivity && activity is not null)
            {
                await activity.RefreshAsync();
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or WebSocketException or GateRejectedException or JsonException)
        {
            error = $"读取角色资料失败（{ex.Message}）";
        }
        finally
        {
            loading = false;
            if (!Stop.IsCancellationRequested)
            {
                StateHasChanged();
            }
        }
    }
}
