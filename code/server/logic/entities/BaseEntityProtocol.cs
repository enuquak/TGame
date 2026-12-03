using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public interface IBaseEntityActions
{
    Task<CounterValue> AdjustAsync(string key, long amount, CancellationToken stop);
    Task ReceiveNoticeAsync(string text, CancellationToken stop);
}

public static class BaseEntityProtocol
{
    public static void Bind(EntityMethods methods)
    {
        methods.BindRequest<IBaseEntityActions, CounterAdjustment, CounterValue>(
            (entity, request, stop) => entity.AdjustAsync(request.Key, request.Amount, stop));
        methods.BindNotice<IBaseEntityActions, EntityNotice>(
            (entity, notice, stop) => entity.ReceiveNoticeAsync(notice.Text, stop));
    }

    public static Task<CounterValue> AdjustAsync(this IEntityCalls calls, string entityId,
        string key, long amount, CancellationToken stop = default) =>
        calls.CallAsync<CounterValue>(entityId, new CounterAdjustment { Key = key, Amount = amount }, stop);

    public static Task ReceiveNoticeAsync(this IEntityCalls calls, string entityId,
        string text, CancellationToken stop = default) =>
        calls.NotifyAsync(entityId, new EntityNotice { Text = text }, stop);
}
