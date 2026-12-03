using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace TGame.Server.Engine;

public sealed class EntityMethods
{
    private readonly Dictionary<string, Func<EntityBase, Any, CancellationToken, Task<Any>>> requests = new();
    private readonly Dictionary<string, Func<EntityBase, Any, Func<CancellationToken, Task>>> notifications = new();

    public void BindRequest<TEntity, TRequest, TReply>(Func<TEntity, TRequest, CancellationToken, Task<TReply>> method)
        where TEntity : class
        where TRequest : IMessage<TRequest>, new()
        where TReply : IMessage<TReply>
    {
        var name = new TRequest().Descriptor.FullName;
        requests.Add(name, async (entity, payload, stop) =>
        {
            var target = RequireTarget<TEntity>(entity, name);
            var reply = await method(target, payload.Unpack<TRequest>(), stop);
            return Any.Pack(reply);
        });
    }

    public void BindNotice<TEntity, TNotice>(Func<TEntity, TNotice, CancellationToken, Task> method)
        where TEntity : class
        where TNotice : IMessage<TNotice>, new()
    {
        var name = new TNotice().Descriptor.FullName;
        notifications.Add(name, (entity, payload) =>
        {
            var target = RequireTarget<TEntity>(entity, name);
            var notice = payload.Unpack<TNotice>();
            return stop => method(target, notice, stop);
        });
    }

    internal Task<Any> CallAsync(EntityBase entity, Any request, CancellationToken stop)
    {
        var name = Any.GetTypeName(request.TypeUrl);
        if (!requests.TryGetValue(name, out var method))
        {
            throw Unsupported(name);
        }

        return method(entity, request, stop);
    }

    internal Func<CancellationToken, Task> GetNotice(EntityBase entity, Any notice)
    {
        var name = Any.GetTypeName(notice.TypeUrl);
        if (!notifications.TryGetValue(name, out var method))
        {
            throw Unsupported(name);
        }

        return method(entity, notice);
    }

    private static T RequireTarget<T>(EntityBase entity, string method) where T : class =>
        entity as T ?? throw Unsupported(method);

    private static RpcException Unsupported(string method) =>
        new(new Status(StatusCode.Unimplemented, $"No entity method for {method}."));
}
