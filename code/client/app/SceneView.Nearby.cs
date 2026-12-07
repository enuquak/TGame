using Microsoft.JSInterop;

namespace TGame.Client;

public partial class SceneView
{
    private DotNetObjectReference<SceneView>? inputOwner;
    private bool TravelObjective => InWorld ? chapter?.Target == "entrance" : chapter?.Target == "return";
    private bool CanUseNearby => CanTravel && !Down && Main.Connected && scene?.Connected == true &&
        snapshot is not null && !acting && !choosing && story is null && storyError is null && !lifetime.IsCancellationRequested;

    private bool farmOpen;
    private bool dockOpen;
    private bool NearDock => snapshot?.DockBoard is { } board && activeEntry.InteractionRadius > 0 &&
        DistanceSquared(snapshot.Self, board.X, board.Y) <= (double)activeEntry.InteractionRadius * activeEntry.InteractionRadius;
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

    private void OpenDock(Admission source)
    {
        if (source != activeEntry || !CanUseNearby)
        {
            return;
        }
        dockOpen = NearDock;
        actionMessage = dockOpen ? null : "请走近码头收集板。";
    }

    private sealed record Nearby(SceneEntity? Actor, double Distance, bool Farm = false, bool Dock = false);

    private Nearby? FindNearby()
    {
        if (!CanUseNearby || activeEntry.InteractionRadius <= 0)
        {
            return null;
        }

        var self = snapshot!.Self;
        var radius = (double)activeEntry.InteractionRadius;
        var targets = snapshot.Entities
            .Where(actor => actor.Kind is "npc" or "tree" or "grass" or "fish" or "ore" or FishingKind)
            .Select(actor => new Nearby(actor, DistanceSquared(self, actor.X, actor.Y)));
        if (activeEntry.GatePoint is { } point)
        {
            targets = targets.Append(new Nearby(null, DistanceSquared(self, point.X, point.Y)));
        }

        if (InWorld && activeEntry.FarmPoint is { } farm)
        {
            targets = targets.Append(new Nearby(null, DistanceSquared(self, farm.X, farm.Y), Farm: true));
        }
        if (snapshot.DockBoard is { } board)
        {
            targets = targets.Append(new Nearby(null, DistanceSquared(self, board.X, board.Y), Dock: true));
        }

        // 站在田畦上优先进圃，避免相邻守桥人的主线标记始终抢走 E。
        return targets.Where(target => target.Distance <= radius * radius)
            .OrderByDescending(target => (target.Farm || target.Dock) && target.Distance == 0)
            .ThenByDescending(target => target.Actor is { } actor && actor.Id == selectedId)
            .ThenByDescending(target => target.Actor is { } actor ? IsChapterTarget(actor) : !target.Farm && !target.Dock && TravelObjective)
            .ThenBy(target => target.Distance)
            .ThenBy(target => target.Actor?.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private string NearbyLabel => activeEntry.IsYard ? yardGarden?.NearbyLabel ?? "靠近田地" : FindNearby() switch
    {
        { Actor: { } actor } => $"{ActionLabel(actor)} · {actor.Name}",
        { Farm: true } => "打开菜圃",
        { Dock: true } => "打开码头收集板",
        { Actor: null } => TravelLabel,
        _ => "靠近后互动"
    };

    [JSInvokable]
    public async Task InteractNearbyAsync(string version)
    {
        if (version != activeEntry.Version || !CanUseNearby)
        {
            return;
        }
        if (activeEntry.IsYard && yardGarden is not null)
        {
            if (await yardGarden.InteractAsync())
            {
                return;
            }
        }
        if (FindNearby() is not { } target)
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
        else if (target.Dock)
        {
            OpenDock(activeEntry);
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
