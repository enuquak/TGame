using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed class BaseCounterEntity(string id, LogicThread logic, PropertySchema schema, EntityPersistence persistence)
    : PersistentEntity<BaseAttributesState>(id, new BaseAttributesState(logic, schema), BaseCounterEntity.ArchiveType, persistence),
      IBaseEntityActions
{
    public const string ArchiveType = "tgame.base.counter";

    protected override Task OnInitializeAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Properties.Score = 0;
        return Task.CompletedTask;
    }

    public Task<CounterValue> AdjustAsync(string key, long amount, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A counter key is required."));
        }

        var counters = Properties.Counters;
        var exists = counters.TryGetValue(key, out var previous);
        long score;
        long counter;
        try
        {
            score = checked(Properties.Score + amount);
            counter = checked(previous + amount);
        }
        catch (OverflowException)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "The adjustment exceeds the counter range."));
        }

        Properties.Score = score;
        counters[key] = counter;
        var details = Properties.Details;
        if (details is null)
        {
            details = new AttributeDetailsState(logic, schema);
            Properties.Details = details;
        }

        details.Label = key;
        if (!exists)
        {
            Properties.Tags.Add(key);
        }

        return Task.FromResult(new CounterValue { Value = score });
    }

    public Task ReceiveNoticeAsync(string text, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Properties.SessionNote = text;
        return Task.CompletedTask;
    }
}
