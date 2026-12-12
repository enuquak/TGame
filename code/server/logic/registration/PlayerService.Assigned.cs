using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    // 逻辑线程独占。只在读档/首写及 Router 登记期间合并相同 ID 的并发打开。
    private readonly Dictionary<string, Task<Player>> opening = new(StringComparer.Ordinal);

    private Task<T> WithAssignedPlayerAsync<T>(string id, Func<Player, Task<T>> action, CancellationToken stop) =>
        WithPlayerAsync(id, async () =>
        {
            var player = await OpenAssignedAsync(id, false, stop);
            try
            {
                return await action(player);
            }
            finally
            {
                if (!owners.ContainsKey(id))
                {
                    await entities.DestroyAsync(id);
                }
            }
        }, stop);

    public Task<Player> OpenAssignedAsync(string playerId, bool createIfMissing, CancellationToken stop = default)
    {
        if (!IdText.IsValid(playerId))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid Player ID.");
        }

        return PeerRpcMethods.InvokeOnLogicAsync(logic, async () =>
        {
            if (entities.Find(playerId) is Player live)
            {
                return live;
            }

            if (opening.TryGetValue(playerId, out var pending))
            {
                return await pending.WaitAsync(stop);
            }

            var work = RestoreOrCreateAsync(playerId, createIfMissing, stop);
            opening.Add(playerId, work);
            try
            {
                return await work;
            }
            finally
            {
                opening.Remove(playerId);
            }
        }, stop);
    }

    private async Task<Player> RestoreOrCreateAsync(string id, bool createIfMissing, CancellationToken stop)
    {
        try
        {
            return await LoadAsync(id, stop);
        }
        catch (RpcException ex) when (createIfMissing && ex.StatusCode == StatusCode.NotFound)
        {
            return await entities.CreateWithIdAsync(id, CreatePlayer, stop);
        }
    }

    internal void BindRegistration(ServerNode node)
    {
        node.Methods.Bind<OpenAssignedPlayer, CharacterLocation>(async (peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.LoginSvr);
            return await WithPlayerAsync(request.PlayerId, async () =>
            {
                var player = await OpenAssignedAsync(request.PlayerId, request.CreateIfMissing, stop);
                var location = new CharacterLocation { PlayerId = player.Id, SoulId = player.SoulId, BaseName = node.Name };
                // Login 仅探测/建立持久身份；尚未被 Gate 认领的 Player 不驻留。
                if (!owners.ContainsKey(player.Id))
                {
                    await entities.DestroyAsync(player.Id);
                }

                return location;
            }, stop);
        });
    }
}
