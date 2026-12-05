using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateMailbox
{
    Task<MailboxResult> MailAsync(Guid session, GatePlayer player, MailCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateMailbox
{
    public Task<MailboxResult> MailAsync(Guid session, GatePlayer player, MailCommand command, CancellationToken stop) =>
        CallAsync<MailboxResult>(player.BaseHost, new GateMailbox
        {
            Control = Control(Get(session), player), Command = command
        }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record MailInput(string Action, string? MailId = null, string? RequestId = null,
        string? Recipient = null, string? Subject = null, string? Body = null);

    private async Task<object> MailAsync(GateWire.Request request, CancellationToken stop)
    {
        if (player == null || backend is not IGateMailbox mailbox)
        {
            throw GateWire.WrongState();
        }

        var input = request.Read<MailInput>();
        var op = input.Action switch
        {
            "list" => MailOperation.List,
            "send" => MailOperation.Send,
            "read" => MailOperation.Read,
            "claim" => MailOperation.Claim,
            "delete" => MailOperation.Delete,
            _ => throw GateWire.Invalid()
        };
        var result = await mailbox.MailAsync(login.SessionId, player, new MailCommand
        {
            Operation = op, MailId = input.MailId ?? "", RequestId = input.RequestId ?? "",
            Recipient = input.Recipient ?? "", Subject = input.Subject ?? "", Body = input.Body ?? ""
        }, stop);
        return new { result.Letters, result.NextCursor };
    }
}
