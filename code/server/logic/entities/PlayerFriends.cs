using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    internal static string FriendStorage(ServerNode node) =>
        node.ConnectedPeers(ProcessType.DBMgrSvr).MinBy(candidate => candidate.Name, StringComparer.Ordinal)?.Name
        ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Friend storage offline.");

    private void BindFriends(ServerNode node)
    {
        node.Methods.Bind<GateFriends, FriendResult>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, id =>
            {
                return node.CallPeerAsync<FriendResult>(FriendStorage(node), new StoredFriends { Owner = id, Command = request.Command }, stop);
            }, stop), queueOnReceive: true);
    }
}
