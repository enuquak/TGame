using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class ChatPanel
{
    private const string Scene = "scene";
    private const string Guild = "guild";
    private const string Private = "private";
    private static readonly IReadOnlyDictionary<string, string> Channels = new Dictionary<string, string>
    {
        [Scene] = "场景", [Guild] = "公会", [Private] = "私聊"
    };

    private sealed record Message(string Id, long Sequence, string SenderName, string Text, DateTimeOffset Created);
    private sealed class Draft
    {
        internal string Text { get; set; } = "";
        internal string? RequestId;
    }

    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter] public bool Paused { get; set; }
    [Parameter] public CancellationToken Stop { get; set; }

    private readonly Dictionary<string, Message> messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Draft> drafts = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource closing = new();
    private Task polling = Task.CompletedTask;
    private readonly List<(string Id, string Name)> friends = [];
    private string friendCursor = "";
    private bool choosingFriend;
    private string channel = Scene;
    private string recipient = "";
    private string recipientInput = "";
    private string scope = "";
    private string label = "";
    private string cursor = "";
    private string? visit;
    private string? status;
    private long generation;
    private bool opened;
    private bool busy;
    private bool more;

    private Draft CurrentDraft => drafts[scope];
    private bool CanRead => channel != Private || recipient.Length > 0;

    protected override void OnParametersSet()
    {
        if (channel == Scene && visit != Entry.Version)
        {
            ResetView();
        }
        visit = Entry.Version;
    }

    protected override void OnInitialized() => polling = PollAsync();

    private void ResetView()
    {
        generation++;
        choosingFriend = false;
        friendCursor = "";
        friends.Clear();
        messages.Clear();
        scope = "";
        cursor = "";
        label = "";
        more = false;
        status = null;
    }

    private async Task ToggleAsync()
    {
        opened = !opened;
        ResetView();
        if (opened)
        {
            await RefreshAsync();
        }
    }

    public Task OpenPrivateAsync(string baseId)
    {
        recipientInput = baseId.Trim();
        return OpenAsync(Private, recipientInput);
    }

    public Task OpenGuildAsync() => OpenAsync(Guild, "");

    private async Task OpenAsync(string kind, string peer)
    {
        opened = true;
        channel = kind;
        if (kind == Private)
        {
            recipient = peer;
        }
        ResetView();
        await RefreshAsync();
        StateHasChanged();
    }

    private async Task ReadFriendsAsync(string after)
    {
        if (busy || channel != Private)
        {
            return;
        }
        busy = true;
        var rendered = generation;
        try
        {
            var page = await Main.CallAsync("friends", new() { ["action"] = "list", ["cursor"] = after }, Stop);
            if (rendered != generation || closing.IsCancellationRequested)
            {
                return;
            }
            if (after.Length == 0)
            {
                friends.Clear();
            }
            foreach (var row in page["entries"]?.AsArray() ?? throw Wire.Missing("entries"))
            {
                if (Wire.Text(row, "status") == "Accepted")
                {
                    friends.Add((Wire.Text(row, "otherId"), Wire.Text(row, "otherName")));
                }
            }
            choosingFriend = true;
            friendCursor = page["nextCursor"]?.GetValue<string>() ?? "";
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested || closing.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsChatError(error))
        {
            if (rendered == generation)
            {
                status = "好友列表暂时不可用，可输入角色 ID。";
            }
        }
        finally
        {
            busy = false;
        }
    }

    private static bool IsChatError(Exception error) => error is GateRejectedException or IOException or WebSocketException
        or InvalidOperationException or JsonException or InvalidDataException;

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(closing.Token))
            {
                if (opened && CanRead && !Paused && !busy && !Stop.IsCancellationRequested)
                {
                    await InvokeAsync(async () =>
                    {
                        await RefreshAsync();
                        StateHasChanged();
                    });
                }
            }
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested || Stop.IsCancellationRequested)
        {
        }
    }

    private JsonObject Command(string action)
    {
        var data = new JsonObject { ["action"] = action, ["channel"] = channel };
        if (channel == Private)
        {
            data["recipient"] = recipient;
        }
        if (scope.Length != 0)
        {
            data["scope"] = scope;
        }
        return data;
    }

    private Task RefreshAsync() => ExchangeAsync(false);
    private Task SendAsync() => ExchangeAsync(true);

    private async Task ExchangeAsync(bool send)
    {
        if (!opened || Paused || busy || !CanRead || closing.IsCancellationRequested || Stop.IsCancellationRequested)
        {
            return;
        }
        if (send && (scope.Length == 0 || string.IsNullOrWhiteSpace(CurrentDraft.Text)))
        {
            return;
        }

        var rendered = generation;
        var command = Command(send ? "send" : "list");
        Draft? sending = null;
        if (send)
        {
            sending = CurrentDraft;
            sending.RequestId ??= Guid.NewGuid().ToString("N");
            command["requestId"] = sending.RequestId;
            command["text"] = sending.Text;
        }
        else if (cursor.Length != 0)
        {
            command["after"] = cursor;
        }

        busy = true;
        try
        {
            var page = await Main.CallAsync("chat", command, Stop);
            if (closing.IsCancellationRequested || Stop.IsCancellationRequested)
            {
                return;
            }

            var confirmed = Wire.Text(page, "scope");
            if (command["scope"] is { } expected && confirmed != expected.GetValue<string>())
            {
                throw Wire.Missing("scope");
            }
            var rows = page["messages"]?.AsArray() ?? throw Wire.Missing("messages");
            if (sending != null)
            {
                if (rows.Count != 1 || Wire.Text(rows[0], "id") != Entry.BaseId + "/" + sending.RequestId)
                {
                    throw Wire.Missing("id");
                }
                sending.RequestId = null;
                sending.Text = "";
            }
            if (generation != rendered)
            {
                return;
            }

            scope = confirmed;
            label = Wire.Text(page, "label");
            drafts.TryAdd(scope, new Draft());
            foreach (var row in rows)
            {
                var id = Wire.Text(row, "id");
                if (!long.TryParse(Wire.Text(row, "sequence"), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                {
                    throw Wire.Missing("sequence");
                }
                messages[id] = new Message(id, sequence, Wire.Text(row, "senderName"), Wire.Text(row, "text"),
                    DateTimeOffset.FromUnixTimeMilliseconds(row!["created"]!.GetValue<long>()));
            }
            if (!send)
            {
                cursor = page["nextCursor"]!.GetValue<string>();
                more = page["hasMore"]!.GetValue<bool>();
            }
            status = send ? "已发送" : null;
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested || closing.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsChatError(error))
        {
            if (generation != rendered || closing.IsCancellationRequested)
            {
                return;
            }
            if (error is GateRejectedException { Message: "PermissionDenied" or "FailedPrecondition" or "NotFound" })
            {
                ResetView();
                status = "当前会话已不可用。";
            }
            else if (error is GateRejectedException { Message: "InvalidArgument" or "AlreadyExists" })
            {
                if (sending != null)
                {
                    sending.RequestId = null;
                }
                status = $"请求被拒绝（{error.Message}）。";
            }
            else
            {
                if (channel == Guild)
                {
                    ResetView();
                }
                status = send ? "发送结果待确认，请按原消息重试。" : $"读取失败（{error.Message}）。";
            }
        }
        finally
        {
            busy = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        closing.Cancel();
        await polling;
        closing.Dispose();
    }
}
