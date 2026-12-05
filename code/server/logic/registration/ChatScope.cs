using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed record ChatScope(string Key, string Label)
{
    internal const int PageSize = 30;
    internal const int TextLimit = 500;

    internal static ChatScope Resolve(StoreChat request, string? guildId)
    {
        var cmd = request.Command;
        if (!IdText.IsValid(request.Sender) || cmd == null || cmd.ExpectedScope.Length > 200)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid chat scope.");
        }

        if (cmd.Channel != ChatChannel.Private && cmd.Recipient.Length != 0)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Unexpected private recipient.");
        }

        ChatScope scope;
        switch (cmd.Channel)
        {
            case ChatChannel.Private when IdText.IsValid(cmd.Recipient) && cmd.Recipient != request.Sender:
                var pair = new[] { request.Sender, cmd.Recipient };
                Array.Sort(pair, StringComparer.Ordinal);
                scope = new ChatScope($"private/{pair[0]}/{pair[1]}", cmd.Recipient);
                break;
            case ChatChannel.Scene when IdText.IsValid(request.SceneId) && !string.IsNullOrWhiteSpace(request.SceneName):
                scope = new ChatScope("scene/" + request.SceneId, request.SceneName);
                break;
            case ChatChannel.Guild when !string.IsNullOrWhiteSpace(guildId):
                scope = new ChatScope("guild/" + guildId, guildId);
                break;
            case ChatChannel.Guild:
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "No current guild membership.");
            default:
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid channel or recipient.");
        }

        if ((cmd.ExpectedScope.Length > 0 || cmd.Send != null || cmd.After.Length > 0) && cmd.ExpectedScope != scope.Key)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Conversation changed; reload before continuing.");
        }
        if (cmd.Send is { } send)
        {
            AccountDirectory.ValidateRequestId(send.RequestId);
            if (string.IsNullOrWhiteSpace(send.Text) ||
                send.Text.Length > TextLimit ||
                send.Text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid chat text.");
            }
        }
        else if (!cmd.HasAfter || cmd.After.Length > 160)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid chat page.");
        }

        return scope;
    }
}
