using Microsoft.JSInterop;

namespace TGame.Client;

public partial class SceneView
{
    private DotNetObjectReference<SceneView>? inputOwner;
    private bool TravelObjective => InWorld ? chapter?.Target == "entrance" : chapter?.Target == "return";
    private bool CanUseNearby => CanTravel && !Down && Main.Connected && scene?.Connected == true &&
        snapshot is not null && !acting && !choosing && story is null && storyError is null && !lifetime.IsCancellationRequested;

    private bool farmOpen;
    private bool NearFarm => InWorld && activeEntry.FarmPoint is { } point && snapshot is { } view &&
        activeEntry.InteractionRadius > 0 && DistanceSquared(view.Self, point.X, point.Y) <= Math.Pow(activeEntry.InteractionRadius, 2);

    private static double DistanceSquared(SceneEntity self, double x, double y) =>
        (x - self.X) * (x - self.X) + (y - self.Y) * (y - self.Y);

    private void OpenFarm(Admission source)
    {
        if (source != activeEntry || !CanUseNearby)
        {
            return;
        }

        farmOpen = NearFarm;
        actionMessage = farmOpen ? null : "请走近菜圃再操作。";
    }

    private Task RefreshFarmInventoryAsync() => panels?.RefreshAsync() ?? Task.CompletedTask;

    private sealed record Nearby(SceneEntity? Actor, double Distance, bool Farm = false);

    private Nearby? FindNearby()
    {
        if (!CanUseNearby || activeEntry.InteractionRadius <= 0)
        {
            return null;
        }

        var self = snapshot!.Self;
        var radius = (double)activeEntry.InteractionRadius;
        var targets = snapshot.Entities
            .Where(actor => actor.Kind is "npc" or "tree" or "grass" or "fish" or FishingKind)
            .Select(actor => new Nearby(actor, DistanceSquared(self, actor.X, actor.Y)));
        if (activeEntry.TravelPoint is { } point)
        {
            targets = targets.Append(new Nearby(null, DistanceSquared(self, point.X, point.Y)));
        }

        if (InWorld && activeEntry.FarmPoint is { } farm)
        {
            targets = targets.Append(new Nearby(null, DistanceSquared(self, farm.X, farm.Y), Farm: true));
        }

        // 站在田畦上优先进圃，避免相邻守桥人的主线标记始终抢走 E。
        return targets.Where(target => target.Distance <= radius * radius)
            .OrderByDescending(target => target.Farm && target.Distance == 0)
            .ThenByDescending(target => target.Actor is { } actor && actor.Id == selectedId)
            .ThenByDescending(target => target.Actor is { } actor ? IsChapterTarget(actor) : !target.Farm && TravelObjective)
            .ThenBy(target => target.Distance)
            .ThenBy(target => target.Actor?.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private string NearbyLabel => FindNearby() switch
    {
        { Actor: { } actor } => $"{ActionLabel(actor)} · {actor.Name}",
        { Farm: true } => "打开菜圃",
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
        else if (target.Farm)
        {
            OpenFarm(activeEntry);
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
