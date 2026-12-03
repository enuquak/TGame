using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace TGame.Server.Engine;

public interface IEntityCalls
{
    Task<TReply> CallAsync<TReply>(string entityId, IMessage request, CancellationToken stop = default)
        where TReply : IMessage<TReply>, new();
    Task NotifyAsync(string entityId, IMessage notice, CancellationToken stop = default);
}

public sealed class EntityDispatcher(LogicThread logic, EntityManager entities, EntityMethods methods, GameLog log) : IEntityCalls
{
    public async Task<TReply> CallAsync<TReply>(string entityId, IMessage request, CancellationToken stop = default)
        where TReply : IMessage<TReply>, new()
    {
        var reply = await DispatchCallAsync(entityId, Any.Pack(request), stop);
        return reply.Unpack<TReply>();
    }

    public Task NotifyAsync(string entityId, IMessage notice, CancellationToken stop = default) =>
        DispatchNoticeAsync(entityId, Any.Pack(notice), stop);

    internal Task<Any> DispatchCallAsync(string entityId, Any request, CancellationToken stop)
    {
        ValidateId(entityId);
        var deadline = PeerRpcMethods.CurrentDeadline.Value;
        return logic.InvokeAsync(async () =>
        {
            var entity = entities.Find(entityId) ??
                throw new RpcException(new Status(StatusCode.Unavailable, $"Entity {entityId} is unavailable."));
            // 逻辑队列跨专用线程，业务回调发起嵌套 RPC 时继续使用上游期限。
            var previous = PeerRpcMethods.CurrentDeadline.Value;
            PeerRpcMethods.CurrentDeadline.Value = deadline;
            try
            {
                return await entities.RunHandlerAsync(entity, token => methods.CallAsync(entity, request, token), stop);
            }
            finally
            {
                PeerRpcMethods.CurrentDeadline.Value = previous;
            }
        }, stop);
    }

    internal async Task DispatchNoticeAsync(string entityId, Any notice, CancellationToken stop)
    {
        ValidateId(entityId);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = logic.InvokeAsync(async () =>
        {
            var entity = entities.Find(entityId);
            if (entity is null)
            {
                accepted.TrySetResult();
                return;
            }

            var handler = methods.GetNotice(entity, notice);
            accepted.TrySetResult();
            try
            {
                // 发送方只等待接收。异步业务仍计入逻辑线程的停机排空。
                await entities.RunHandlerAsync(entity, handler, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // 实体销毁会取消已接收的通知。
            }
            catch (Exception error)
            {
                log.Error(ServerLogEvents.EntityNoticeFailed, nameof(EntityDispatcher), entity: entityId, detail: error.ToString());
            }
        }, stop);

        await Task.WhenAny(accepted.Task, work);
        if (!accepted.Task.IsCompleted)
        {
            await work;
        }
    }

    private static void ValidateId(string id)
    {
        if (!IdText.IsValid(id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid entity ID."));
        }
    }
}
