using System.Globalization;
using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateChat
{
    Task<ChatPage> ChatAsync(Guid session, GatePlayer player, ChatCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateChat
{
    public Task<ChatPage> ChatAsync(Guid session, GatePlayer player, ChatCommand command, CancellationToken stop) =>
        CallAsync<ChatPage>(player.BaseHost, new GateChat { Control = Control(Get(session), player), Command = command }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record ChatInput(string Action, string Channel, string? Recipient = null, string? Scope = null,
        string? After = null, string? RequestId = null, string? Text = null);

    private async Task<object> ChatAsync(GateWire.Request request, CancellationToken stop)
    {
        if (player == null || backend is not IGateChat chat)
        {
            throw GateWire.WrongState();
        }

        var input = request.Read<ChatInput>();
        var command = new ChatCommand
        {
            Channel = input.Channel switch
            {
                "private" => ChatChannel.Private,
                "scene" => ChatChannel.Scene,
                "guild" => ChatChannel.Guild,
                _ => throw GateWire.Invalid()
            },
            Recipient = input.Recipient ?? "",
            ExpectedScope = input.Scope ?? ""
        };
        if (input.Action == "list" && input.Text == null && input.RequestId == null)
        {
            command.After = input.After ?? "";
        }
        else if (input.Action == "send" && input.After == null)
        {
            command.Send = new ChatSend { RequestId = input.RequestId ?? "", Text = input.Text ?? "" };
        }
        else
        {
            throw GateWire.Invalid();
        }

        var page = await chat.ChatAsync(login.SessionId, player, command, stop);
        return new
        {
            page.Scope, page.Label, page.NextCursor, page.HasMore,
            Messages = page.Messages.Select(message => new
            {
                message.Id, Sequence = message.Sequence.ToString(CultureInfo.InvariantCulture),
                message.Sender, message.SenderName, message.Text, message.Created
            })
        };
    }
}
