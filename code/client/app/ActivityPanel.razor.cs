using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

internal sealed record ClientGift(int ThroughRank, string ItemId, int Quantity);
internal sealed record ClientSeason(string Key, string Name, long Start, long End, string Phase,
    string ItemId, int PointsPerUnit, ClientGift[] Rewards);
internal sealed record ClientRank(string Player, string Name, string Score, long Rank, string Reward);
internal sealed record ClientActivity(string Owner, string Season, ClientSeason[] Seasons, ClientRank[] Rows,
    ClientRank? Mine, string NextCursor, bool Frozen);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ClientActivity))]
internal partial class ActivityJson : JsonSerializerContext;

public partial class ActivityPanel
{
    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public string Owner { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public Func<string, string?>? ItemName { get; set; }

    private ClientActivity? view;
    private ClientSeason? Current => view?.Seasons.FirstOrDefault(s => s.Key == view.Season);
    private bool busy;
    private string? error;

    protected override Task OnInitializedAsync() => RefreshAsync();
    internal Task RefreshAsync() => LoadAsync(view?.Season ?? "", "");
    private Task NextAsync() => LoadAsync(view!.Season, view.NextCursor);
    private Task SwitchAsync(ChangeEventArgs e) => LoadAsync(e.Value?.ToString() ?? "", "");
    private string Item(string id) => ItemName?.Invoke(id) ?? id;
    private static string Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    private static string Phase(string phase) => phase switch { "Open" => "进行中", "Upcoming" => "未开始", _ => "已结束" };
    private static string Reward(string state) => state switch
    {
        "PendingClose" => "待结榜",
        "PendingMail" => "待投递",
        "Mailed" => "奖励已投至邮箱",
        _ => "未获排名奖励"
    };

    private async Task LoadAsync(string season, string cursor)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        error = null;
        try
        {
            var reply = await Main.CallAsync("activities", new() { ["season"] = season, ["cursor"] = cursor }, Stop);
            var page = reply.Deserialize(ActivityJson.Default.ClientActivity);
            if (page is null || page.Owner != Owner)
            {
                throw new InvalidDataException("活动榜归属不匹配。");
            }
            view = page;
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or WebSocketException or GateRejectedException or JsonException)
        {
            error = $"活动榜读取失败（{ex.Message}）";
        }
        finally
        {
            busy = false;
            if (!Stop.IsCancellationRequested)
            {
                StateHasChanged();
            }
        }
    }
}
