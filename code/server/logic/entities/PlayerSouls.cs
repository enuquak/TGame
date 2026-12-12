using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSouls(LogicThread logic, EntityManager entities, IEntityCalls calls, IdGenerator ids)
{
    private readonly Dictionary<string, (string BaseId, string Controller, Task<PlayerSoul> Binding)> pending = new(StringComparer.Ordinal);

    public async Task<PlayerSoul> BindAsync(string baseId, string soulId, CancellationToken stop = default, string controller = "")
    {
        if (!IdText.IsValid(baseId) || !IdText.IsValid(soulId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid Player and soul IDs are required."));
        }

        if (baseId == soulId)
        {
            throw Conflict("Player and soul IDs must differ.");
        }

        try
        {
            return await PeerRpcMethods.InvokeOnLogicAsync(logic, () => BindOnLogicAsync(baseId, soulId, controller, stop), stop);
        }
        catch (OperationCanceledException)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "PlayerSoul binding was cancelled."));
        }
        catch (InvalidOperationException error)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, error.Message));
        }
    }

    private async Task<PlayerSoul> BindOnLogicAsync(string baseId, string soulId, string controller, CancellationToken stop)
    {
        if (pending.TryGetValue(soulId, out var entry))
        {
            if (entry.BaseId != baseId || entry.Controller != controller)
            {
                throw Conflict($"Soul {soulId} is being bound to another Player.");
            }

            return await entry.Binding.WaitAsync(stop);
        }

        var binding = VerifyAndBindAsync(baseId, soulId, controller, stop);
        pending.Add(soulId, (baseId, controller, binding));
        try
        {
            return await binding;
        }
        finally
        {
            pending.Remove(soulId);
        }
    }

    private async Task<PlayerSoul> VerifyAndBindAsync(string baseId, string soulId, string controller, CancellationToken stop)
    {
        PlayerPair pair;
        try
        {
            Google.Protobuf.IMessage request = controller.Length == 0
                ? new GetPlayerPair()
                : new GetControlledPair { Controller = controller };
            pair = await calls.CallAsync<PlayerPair>(baseId, request, stop);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unimplemented)
        {
            throw Conflict($"Entity {baseId} cannot provide a Player pair.");
        }

        if (pair.BaseId != baseId || pair.SoulId != soulId)
        {
            throw Conflict($"Player {baseId} does not own soul {soulId}.");
        }

        stop.ThrowIfCancellationRequested();
        var existing = entities.Find(soulId);
        if (existing is PlayerSoul soul && soul.BaseId == baseId)
        {
            if (controller.Length != 0)
            {
                soul.BaseHost = pair.BaseHost;
            }
            return soul;
        }

        if (existing is not null)
        {
            throw Conflict($"Entity {soulId} already exists with a different binding.");
        }

        try
        {
            return await entities.CreateWithIdAsync(soulId, id => new PlayerSoul(id, baseId, logic, ids)
            {
                BaseHost = pair.BaseHost
            }, stop);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists)
        {
            throw Conflict(error.Status.Detail);
        }
        catch (EntityIdInUseException error)
        {
            throw Conflict(error.Message);
        }
    }

    private static RpcException Conflict(string detail) => new(new Status(StatusCode.FailedPrecondition, detail));
}
