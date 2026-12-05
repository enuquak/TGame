using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateFriends
{
    Task<FriendResult> FriendsAsync(Guid session, GatePlayer player, FriendCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateFriends
{
    public Task<FriendResult> FriendsAsync(Guid session, GatePlayer player, FriendCommand command, CancellationToken stop) =>
        CallAsync<FriendResult>(player.BaseHost, new GateFriends
        {
            Control = Control(Get(session), player), Command = command
        }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record FriendInput(string Action, string? OtherId = null, string? ApplicationId = null,
        string? ApplyToken = null, string? Cursor = null);

    private async Task<object> FriendsAsync(GateWire.Request request, CancellationToken stop)
    {
        if (player == null || backend is not IGateFriends friends)
        {
            throw GateWire.WrongState();
        }

        var input = request.Read<FriendInput>();
        var op = input.Action switch
        {
            "list" => FriendOperation.List,
            "inspect" => FriendOperation.Inspect,
            "apply" => FriendOperation.Apply,
            "accept" => FriendOperation.Accept,
            "reject" => FriendOperation.Reject,
            "remove" => FriendOperation.Remove,
            _ => throw GateWire.Invalid()
        };
        var command = new FriendCommand
        {
            Operation = op, OtherId = input.OtherId ?? "", ApplicationId = input.ApplicationId ?? "",
            ApplyToken = input.ApplyToken ?? "", Cursor = input.Cursor ?? ""
        };
        var result = await friends.FriendsAsync(login.SessionId, player, command, stop);
        return new { result.Entries, result.NextCursor };
    }
}
