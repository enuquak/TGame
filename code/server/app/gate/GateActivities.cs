using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateActivities
{
    Task<ActivityPage> ActivitiesAsync(Guid session, GatePlayer player, ActivityQuery query, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateActivities
{
    public Task<ActivityPage> ActivitiesAsync(Guid session, GatePlayer player, ActivityQuery query, CancellationToken stop) =>
        CallAsync<ActivityPage>(player.BaseHost, new GateActivity { Control = Control(Get(session), player), Query = query }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record ActivityInput(string Season = "", string Cursor = "", int Limit = 10);

    private Task<ActivityPage> ActivitiesAsync(GateWire.Request request, CancellationToken stop)
    {
        if (player == null || backend is not IGateActivities service)
        {
            throw GateWire.WrongState();
        }
        var input = request.Read<ActivityInput>();
        var query = new ActivityQuery { Season = input.Season, Cursor = input.Cursor, Limit = input.Limit };
        return service.ActivitiesAsync(login.SessionId, player, query, stop);
    }
}
