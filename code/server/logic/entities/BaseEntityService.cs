using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class BaseEntityService(LogicThread logic, EntityManager entities, PropertySchema schema, EntityPersistence persistence)
{
    public void Bind(ServerNode node)
    {
        if (node.Type != ProcessType.BaseSvr)
        {
            throw new InvalidOperationException("Base counter management requires a BaseSvr.");
        }

        node.Methods.Bind<OpenBaseCounter, BaseCounterOpened>(OpenAsync);
    }

    private async Task<BaseCounterOpened> OpenAsync(PeerIdentity peer, OpenBaseCounter request, CancellationToken stop)
    {
        if (ServerProcess.Parse(peer.Name).Type != ProcessType.GateSvr)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Only GateSvr can open a base counter."));
        }

        BaseCounterEntity entity;
        switch (request.IdentityCase)
        {
            case OpenBaseCounter.IdentityOneofCase.Create:
                entity = await entities.CreateAsync(CreateCounter, stop);
                break;
            case OpenBaseCounter.IdentityOneofCase.LoadId when IdText.IsValid(request.LoadId):
                entity = await entities.LoadAsync(request.LoadId, CreateCounter, stop);
                break;
            default:
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Specify create or a valid load ID."));
        }

        return new BaseCounterOpened { EntityId = entity.Id };
    }

    private BaseCounterEntity CreateCounter(string id) => new(id, logic, schema, persistence);
}
