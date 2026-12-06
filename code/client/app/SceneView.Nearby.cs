using Microsoft.JSInterop;

namespace TGame.Client;

public partial class SceneView
{
    private DotNetObjectReference<SceneView>? inputOwner;
    private bool TravelObjective => InWorld ? chapter?.Target == "entrance" : chapter?.Target == "return";
    private bool CanUseNearby => CanTravel && !Down && Main.Connected && scene?.Connected == true &&
        snapshot is not null && !acting && !choosing && story is null && storyError is null && !lifetime.IsCancellationRequested;

    private sealed record Nearby(SceneEntity? Actor, double Distance);

    private Nearby? FindNearby()
    {
        if (!CanUseNearby || activeEntry.InteractionRadius <= 0)
        {
            return null;
        }

        var self = snapshot!.Self;
        double Distance(double x, double y) => (x - self.X) * (x - self.X) + (y - self.Y) * (y - self.Y);
        var radius = (double)activeEntry.InteractionRadius;
        var targets = snapshot.Entities
            .Where(actor => actor.Kind is "npc" or "tree" or "grass" or "fish")
            .Select(actor => new Nearby(actor, Distance(actor.X, actor.Y)));
        if (activeEntry.TravelPoint is { } point)
        {
            targets = targets.Append(new Nearby(null, Distance(point.X, point.Y)));
        }

        // 同在范围内依次考虑玩家手选、当前任务目标、距离。
        return targets.Where(target => target.Distance <= radius * radius)
            .OrderByDescending(target => target.Actor is { } actor && actor.Id == selectedId)
            .ThenByDescending(target => target.Actor is { } actor ? IsChapterTarget(actor) : TravelObjective)
            .ThenBy(target => target.Distance)
            .ThenBy(target => target.Actor?.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private string NearbyLabel => FindNearby() switch
    {
        { Actor: { } actor } => $"{ActionLabel(actor)} · {actor.Name}",
        { Actor: null } => TravelLabel,
        _ => "靠近后互动"
    };

    [JSInvokable]
    public async Task InteractNearbyAsync(string version)
    {
        if (version != activeEntry.Version || FindNearby() is not { } target)
        {
            return;
        }

        if (target.Actor is { } actor)
        {
            SelectActor(actor, false);
            await ActAsync(activeEntry, actor);
        }
        else
        {
            await TravelAsync(activeEntry);
        }
        if (!lifetime.IsCancellationRequested)
        {
            StateHasChanged();
        }
    }
}
