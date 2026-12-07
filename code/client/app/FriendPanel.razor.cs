using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class FriendPanel
{
    private sealed record Row(string OtherId, string Name, string ApplicationId, string Status, bool Incoming);
    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public string Owner { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public bool CanVisit { get; set; }
    [Parameter] public EventCallback<string> VisitYard { get; set; }

    private readonly List<Row> rows = [];
    private string cursor = "";
    private string otherId = "";
    private (string OtherId, string Token)? pendingApply;
    private bool busy;
    private bool loaded;
    private string? error;
    private string? notice;

    protected override Task OnInitializedAsync() => RefreshAsync();
    private Task RefreshAsync() => RunAsync(() => ReadPageAsync(""));
    private Task MoreAsync() => RunAsync(() => ReadPageAsync(cursor));

    private async Task ReadPageAsync(string after)
    {
        var data = await Main.CallAsync("friends", new() { ["action"] = "list", ["cursor"] = after }, Stop);
        var entries = data["entries"]?.AsArray() ?? throw Wire.Missing("entries");
        var page = entries.Select(entry => new Row(Wire.Text(entry, "otherId"), Wire.Text(entry, "otherName"),
            Wire.Text(entry, "applicationId"), Wire.Text(entry, "status"),
            entry?["incoming"]?.GetValue<bool>() ?? throw Wire.Missing("incoming"))).ToArray();
        if (page.Any(row => row.Status is not ("Pending" or "Accepted")))
        {
            throw Wire.Missing("status");
        }
        if (after.Length == 0)
        {
            rows.Clear();
        }
        rows.AddRange(page);
        cursor = data["nextCursor"]?.GetValue<string>() ?? throw Wire.Missing("nextCursor");
        loaded = true;
    }

    private Task ApplyAsync() => RunAsync(async () =>
    {
        var target = otherId.Trim();
        if (target == Owner)
        {
            throw new InvalidDataException("不能向自己发送申请。");
        }
        if (pendingApply?.OtherId != target)
        {
            var inspected = await Main.CallAsync("friends", new() { ["action"] = "inspect", ["otherId"] = target }, Stop);
            var entry = inspected["entries"]?.AsArray().SingleOrDefault();
            if (Wire.Text(entry, "otherId") != target)
            {
                throw Wire.Missing("otherId");
            }
            var status = Wire.Text(entry, "status");
            if (status is "Pending" or "Accepted")
            {
                notice = status == "Accepted" ? "你们已是好友。" : "已有待确认的申请。";
                await ReadPageAsync("");
                return;
            }
            pendingApply = (target, entry?["applyToken"]?.GetValue<string>() ?? throw Wire.Missing("applyToken"));
        }

        var result = await Main.CallAsync("friends", new()
        {
            ["action"] = "apply", ["otherId"] = target, ["applyToken"] = pendingApply.Value.Token
        }, Stop);
        pendingApply = null;
        otherId = "";
        var relation = result["entries"]?.AsArray().SingleOrDefault();
        notice = Wire.Text(relation, "status") == "Accepted" ? "你们已是好友。" : "好友申请待确认。";
        await ReadPageAsync("");
    });

    private Task ChangeAsync(string action, Row row) => RunAsync(async () =>
    {
        await Main.CallAsync("friends", new()
        {
            ["action"] = action, ["otherId"] = row.OtherId, ["applicationId"] = row.ApplicationId
        }, Stop);
        notice = action switch { "accept" => "已成为好友。", "reject" => "已拒绝申请。", _ => "已移除好友。" };
        await ReadPageAsync("");
    });

    private async Task RunAsync(Func<Task> operation)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        error = null;
        notice = null;
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (GateRejectedException rejected)
        {
            if (rejected.Message is "InvalidArgument" or "NotFound" or "FailedPrecondition" or "PermissionDenied")
            {
                pendingApply = null;
            }
            error = rejected.Message switch
            {
                "NotFound" => "找不到该角色。",
                "InvalidArgument" => "请核对角色 ID。",
                "FailedPrecondition" => "这条申请已经变化，请刷新好友列表。",
                "PermissionDenied" => "当前角色无权处理这条申请。",
                _ => $"好友操作失败（{rejected.Message}）"
            };
        }
        catch (Exception failure) when (failure is IOException or WebSocketException or JsonException or InvalidOperationException or InvalidDataException)
        {
            error = failure.Message;
        }
        finally
        {
            busy = false;
        }
    }
}
