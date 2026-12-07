using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint(string id, SceneInstance scene, LogicThread logic, PropertySchema schema,
    TimeProvider? clock = null, FarmOptions? farm = null, DockOptions? dock = null)
    : SinglePointBase(id)
{
    public SceneInstance Scene { get; } = scene;
    internal TimeProvider GameClock { get; } = clock ?? TimeProvider.System;

    internal bool? Raining
    {
        get
        {
            if (farm?.Weather is null || Scene.Kind != SceneKind.World || Properties.DefinitionName != farm.Scene)
            {
                return null;
            }
            long day = farm.GameDayAt(GameClock.GetUtcNow().ToUnixTimeMilliseconds());
            return farm.RainsOn(day);
        }
    }

    internal WorldEventHandoff? Coordinator { get; set; }
    public SceneAttributesState Properties { get; } = new(logic, schema);

    internal Task<SceneEventResult> HandleEventAsync(SceneEventRequest request, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (Coordinator is { } coordinator)
        {
            return coordinator.EventAsync(request, stop);
        }
        if (request.HasExpectedCoordinatorEpoch)
        {
            throw WorldCoordinatorRpc.Stale();
        }
        if (request.Trigger)
        {
            Properties.EventTriggered = true;
        }

        return Task.FromResult(new SceneEventResult { Triggered = Properties.EventTriggered });
    }
}

public static class SceneProtocol
{
    public static void Bind(EntityMethods methods)
    {
        methods.BindRequest<SceneSinglePoint, SceneEventRequest, SceneEventResult>(
            (point, request, stop) => point.HandleEventAsync(request, stop));
    }
}
