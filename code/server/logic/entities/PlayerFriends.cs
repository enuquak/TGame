using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    private void BindFriends(ServerNode node)
    {
        node.Methods.Bind<GateFriends, FriendResult>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, id =>
            {
                var storage = node.ConnectedPeers(ProcessType.DBMgrSvr).MinBy(candidate => candidate.Name, StringComparer.Ordinal)
                    ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Friend storage offline.");
                return node.CallPeerAsync<FriendResult>(storage.Name, new StoredFriends { Owner = id, Command = request.Command }, stop);
            }, stop), queueOnReceive: true);
    }
}
