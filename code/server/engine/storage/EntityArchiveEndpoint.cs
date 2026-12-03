using Grpc.Core;
using TGame.Transport;

namespace TGame.Server.Engine;

public interface IEntityArchiveStore
{
    Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop);
    Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop);
}

public sealed class EntityArchiveClient(ServerNode node, EntityStorageOptions options) : IEntityArchiveStore
{
    public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) =>
        node.CallPeerAsync<ArchiveRecord>(options.Select(request.EntityId), request, stop);

    public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop) =>
        node.CallPeerAsync<ArchiveAck>(options.Select(request.EntityId), request, stop);
}

public sealed class EntityArchiveEndpoint(ServerNode node, EntityStorageOptions options, EntityStorageQueue queue,
    IEntityArchiveStore store)
{
    public void Bind()
    {
        if (node.Type != ProcessType.DBMgrSvr)
        {
            throw new InvalidOperationException("The entity archive endpoint requires a DBMgrSvr.");
        }

        node.Methods.Bind<ArchiveRead, ArchiveRecord>((peer, request, stop) =>
        {
            ValidateTarget(peer, request.EntityId, request.EntityType);
            return queue.RunAsync(request.EntityId, token => store.ReadAsync(request, token), stop);
        }, queueOnReceive: true);

        node.Methods.Bind<ArchiveWrite, ArchiveAck>((peer, request, stop) =>
        {
            ValidateTarget(peer, request.EntityId, request.EntityType);
            if (!IdText.IsValid(request.RequestId) || request.ExpectedVersion < 0 || request.SchemaVersion <= 0)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid archive write identity or version."));
            }

            return queue.RunAsync(request.EntityId, token => store.WriteAsync(request, token), stop);
        }, queueOnReceive: true);
    }

    private void ValidateTarget(PeerIdentity peer, string id, string type)
    {
        if (ServerProcess.Parse(peer.Name).Type != ProcessType.BaseSvr)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Only BaseSvr can access the entity archive."));
        }

        if (!IdText.IsValid(id) || string.IsNullOrWhiteSpace(type))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid persistent entity identity."));
        }

        if (options.Select(id) != node.Name)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The entity is assigned to a different DBMgrSvr."));
        }
    }
}
