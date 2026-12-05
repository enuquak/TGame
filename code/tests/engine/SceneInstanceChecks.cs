using TGame;
using TGame.Server.Engine;

internal static class SceneInstanceChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        await services.Ids.InitializeAsync(stop);
        await using var logic = new LogicThread(LogicThreadChecks.CreateConfiguration());
        var scenes = new SceneInstances(logic, services.Ids);
        logic.Start();

        var world = await logic.InvokeAsync(() => Task.FromResult(scenes.Create(SceneKind.World)), stop);
        ExpectThreadRejection(() => scenes.Create(SceneKind.Dungeon), nameof(scenes.Create));
        ExpectThreadRejection(() => scenes.Find(world.Id), nameof(scenes.Find));
        ExpectThreadRejection(() => scenes.Close(world), nameof(scenes.Close));

        await logic.InvokeAsync(() =>
        {
            CheckLifecycle(logic, scenes, world);
            return Task.CompletedTask;
        }, stop);
    }

    private static void CheckLifecycle(LogicThread logic, SceneInstances scenes, SceneInstance world)
    {
        var first = scenes.Create(SceneKind.Dungeon);
        var second = scenes.Create(SceneKind.Dungeon);
        var ids = new HashSet<string>();
        foreach (var scene in new[] { world, first, second })
        {
            if (!IdText.IsValid(scene.Id) || !ids.Add(scene.Id))
            {
                throw new Exception($"Expected a distinct, valid scene ID, got '{scene.Id}'.");
            }

            if (!ReferenceEquals(scenes.Find(scene.Id), scene))
            {
                throw new Exception($"Lookup did not return the original scene {scene.Id}.");
            }
        }

        if (world.Kind != SceneKind.World || first.Kind != SceneKind.Dungeon || second.Kind != SceneKind.Dungeon)
        {
            throw new Exception("Each scene must retain its requested kind.");
        }

        var copy = new SceneInstance(logic, first.Id, first.Kind);
        if (scenes.Close(copy) || !ReferenceEquals(scenes.Find(first.Id), first))
        {
            throw new Exception("A different instance with the same ID must not close the registered scene.");
        }

        if (!scenes.Close(first) || scenes.Find(first.Id) is not null || scenes.Close(first))
        {
            throw new Exception("Closing a scene must remove it and a second close must return false.");
        }

        if (!ReferenceEquals(scenes.Find(world.Id), world) || !ReferenceEquals(scenes.Find(second.Id), second))
        {
            throw new Exception("Closing one dungeon affected another live scene.");
        }
    }

    private static void ExpectThreadRejection(Action action, string operation)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new Exception($"{operation} accepted a call outside the logic thread.");
    }
}
