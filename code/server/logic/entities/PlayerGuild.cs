using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    private void BindGuilds(ServerNode node)
    {
        node.Methods.Bind<GateGuild, GuildResult>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, id =>
            {
                var db = node.ConnectedPeers(ProcessType.DBMgrSvr).MinBy(candidate => candidate.Name, StringComparer.Ordinal)
                    ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Guild storage unavailable.");
                var query = new StoredGuildRequest { Actor = id, Command = request.Command };
                return node.CallPeerAsync<GuildResult>(db.Name, query, stop);
            }, stop), queueOnReceive: true);
    }
}
