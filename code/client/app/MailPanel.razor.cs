using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class MailPanel
{
    private sealed record Letter(string Id, string Subject, string Body, string Sender, bool Read,
        string Item, int Quantity, bool Claimed);
    private sealed record Draft(string Recipient, string Subject, string Body);

    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public string Owner { get; set; } = "";
    [Parameter] public CancellationToken Stop { get; set; }
    [Parameter] public Func<string, string?>? ItemName { get; set; }
    [Parameter] public EventCallback OnClaimed { get; set; }

    private readonly List<Letter> letters = [];
    private bool open;
    private bool busy;
    private string next = "";
    private string recipient = "";
    private string subject = "";
    private string body = "";
    private string requestId = "";
    private Draft? pending;
    private string? message;
    private string? selected;

    private async Task ToggleAsync()
    {
        open = !open;
        if (open)
        {
            await ReloadAsync();
        }
    }

    private Task ReloadAsync() => RunAsync(() => ListAsync(""));
    private Task MoreAsync() => RunAsync(() => ListAsync(next));

    private async Task ListAsync(string cursor)
    {
        var result = await Main.CallAsync("mailbox", new() { ["action"] = "list", ["mailId"] = cursor }, Stop);
        var rows = result["letters"]?.AsArray() ?? throw Wire.Missing("letters");
        var page = rows.Select(value => new Letter(Wire.Text(value, "id"), Wire.Text(value, "subject"),
            Wire.Text(value, "body"), value!["sender"]!.GetValue<string>(), value["hasRead"]!.GetValue<bool>(),
            value["itemId"]!.GetValue<string>(), value["quantity"]!.GetValue<int>(), value["claimed"]!.GetValue<bool>())).ToArray();
        if (cursor.Length == 0)
        {
            letters.Clear();
        }
        letters.AddRange(page);
        next = result["nextCursor"]?.GetValue<string>() ?? "";
    }

    private Task ReadAsync(Letter letter) => RunAsync(async () =>
    {
        await ExecuteAsync("read", letter);
        selected = letter.Id;
        letters[letters.IndexOf(letter)] = letter with { Read = true };
    });

    private Task ClaimAsync(Letter letter) => RunAsync(async () =>
    {
        await ExecuteAsync("claim", letter);
        letters[letters.IndexOf(letter)] = letter with { Read = true, Claimed = true };
        await OnClaimed.InvokeAsync();
        message = "附件已放入背包。";
    });

    private Task DeleteAsync(Letter letter) => RunAsync(async () =>
    {
        await ExecuteAsync("delete", letter);
        letters.Remove(letter);
        selected = null;
    });

    private Task<JsonObject> ExecuteAsync(string action, Letter letter) =>
        Main.CallAsync("mailbox", new() { ["action"] = action, ["mailId"] = letter.Id }, Stop);

    private Task SendAsync() => RunAsync(async () =>
    {
        var draft = new Draft(recipient.Trim(), subject.Trim(), body.Trim());
        if (draft != pending)
        {
            requestId = Guid.NewGuid().ToString("N");
            pending = draft;
        }
        await Main.CallAsync("mailbox", new()
        {
            ["action"] = "send", ["recipient"] = draft.Recipient, ["subject"] = draft.Subject,
            ["body"] = draft.Body, ["requestId"] = requestId
        }, Stop);
        pending = null;
        subject = "";
        body = "";
        message = "信件已送达收件箱。";
    });

    private async Task RunAsync(Func<Task> action)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        message = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or WebSocketException or GateRejectedException or JsonException)
        {
            message = $"操作未确认（{ex.Message}），请重试。";
        }
        finally
        {
            busy = false;
        }
    }
}
