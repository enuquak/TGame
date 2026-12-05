using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    internal async Task GrantMailAsync(GameLetter letter, ServerConfiguration config, CancellationToken stop)
    {
        if (letter.Id.Length == 0 || letter.Quantity <= 0 || !config.Items.ContainsKey(letter.ItemId))
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Invalid mail attachment.");
        }

        if (!properties.MailClaims.ContainsKey(letter.Id))
        {
            properties.Inventory.TryGetValue(letter.ItemId, out var previous);
            if (previous > long.MaxValue - letter.Quantity)
            {
                throw AccountDirectory.Error(StatusCode.OutOfRange, "Inventory balance overflow.");
            }

            // 领取标记和物品数量属于同一份 Player 存档。该来源不触发采集任务或经验。
            properties.Inventory[letter.ItemId] = previous + letter.Quantity;
            properties.MailClaims.Add(letter.Id, true);
        }

        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }
    }
}

public sealed partial class PlayerService
{
    private void BindMailbox(ServerNode node, ServerConfiguration config)
    {
        node.Methods.Bind<GateMailbox, MailboxResult>((peer, request, stop) =>
            ReadOwnedAsync(peer, request.Control, async id =>
            {
                var store = node.ConnectedPeers(ProcessType.DBMgrSvr).MinBy(candidate => candidate.Name, StringComparer.Ordinal)
                    ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Mailbox storage is offline.");
                var query = new StoredMailboxRequest { Owner = id, Command = request.Command };
                var result = await node.CallPeerAsync<MailboxResult>(store.Name, query, stop);
                if (query.Command.Operation != MailOperation.Claim)
                {
                    return result;
                }

                var letter = result.Letters.Single();
                if (letter.Id != query.Command.MailId)
                {
                    throw AccountDirectory.Error(StatusCode.DataLoss, "Unexpected mail receipt.");
                }
                if (!letter.Claimed)
                {
                    var player = entities.Find(id) as Player
                        ?? throw AccountDirectory.Error(StatusCode.Unavailable, "Player is closing.");
                    await player.GrantMailAsync(letter, config, stop);
                    query.ConfirmClaim = true;
                    result = await node.CallPeerAsync<MailboxResult>(store.Name, query, stop);
                }
                return result;
            }, stop), queueOnReceive: true);
    }
}
