using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public sealed class EntityRouting(ServerNode node, EntityDispatcher local, RouterOwnership ownership) : IEntityCalls
{
    public void Bind()
    {
        if (node.Type == ProcessType.RouterSvr)
        {
            node.Methods.Bind<RouteEntity, EntityResponse>((peer, message, stop) =>
            {
                if (ServerProcess.Parse(peer.Name).Type == ProcessType.RouterSvr)
                {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Inter-router forwarding is disabled."));
                }

                return ForwardAsync(message.Invocation, stop);
            });
            return;
        }

        node.Methods.Bind<DeliverEntity, EntityResponse>(DeliverAsync);
    }

    public async Task<TReply> CallAsync<TReply>(string entityId, IMessage request, CancellationToken stop = default)
        where TReply : IMessage<TReply>, new()
    {
        var response = await SendAsync(new EntityInvocation { EntityId = entityId, Request = Any.Pack(request) }, stop);
        if (response.Result is null || !response.Result.Is(new TReply().Descriptor))
        {
            throw new InvalidDataException("Unexpected entity response type.");
        }

        return response.Result.Unpack<TReply>();
    }

    public Task NotifyAsync(string entityId, IMessage notice, CancellationToken stop = default) =>
        SendAsync(new EntityInvocation { EntityId = entityId, Notice = Any.Pack(notice) }, stop);

    private Task<EntityResponse> SendAsync(EntityInvocation invocation, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (node.Type == ProcessType.RouterSvr)
        {
            return ForwardAsync(invocation, stop);
        }

        return node.CallMemberAsync<EntityResponse>(node.SelectRouter(), new RouteEntity { Invocation = invocation }, stop);
    }

    private async Task<EntityResponse> ForwardAsync(EntityInvocation invocation, CancellationToken stop)
    {
        Validate(invocation);
        var owner = await ownership.ResolveAsync(invocation.EntityId, stop);
        if (owner is null)
        {
            if (invocation.OperationCase == EntityInvocation.OperationOneofCase.Notice)
            {
                return new EntityResponse();
            }

            throw new RpcException(new Status(StatusCode.Unavailable, $"No owner for entity {invocation.EntityId}."));
        }

        return await node.CallMemberAsync<EntityResponse>(owner, new DeliverEntity { Invocation = invocation }, stop);
    }

    private async Task<EntityResponse> DeliverAsync(PeerIdentity peer, DeliverEntity message, CancellationToken stop)
    {
        if (ServerProcess.Parse(peer.Name).Type != ProcessType.RouterSvr)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Only a router can deliver an entity invocation."));
        }

        var invocation = message.Invocation;
        Validate(invocation);
        if (invocation.OperationCase == EntityInvocation.OperationOneofCase.Notice)
        {
            await local.DispatchNoticeAsync(invocation.EntityId, invocation.Notice, stop);
            return new EntityResponse();
        }

        return new EntityResponse { Result = await local.DispatchCallAsync(invocation.EntityId, invocation.Request, stop) };
    }

    private static void Validate(EntityInvocation? invocation)
    {
        if (invocation is null || !IdText.IsValid(invocation.EntityId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid entity ID is required."));
        }

        var payload = invocation.Request ?? invocation.Notice;
        if (payload is null || string.IsNullOrWhiteSpace(Any.GetTypeName(payload.TypeUrl)))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A typed entity operation is required."));
        }
    }
}
