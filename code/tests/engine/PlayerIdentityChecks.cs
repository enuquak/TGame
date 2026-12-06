using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class PlayerIdentityChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();

        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var entities = new EntityManager(logic, services.Ids, routers);
        var mongo = new MemoryArchiveCommands();
        var collection = new EntityStorageOptions().CollectionName;
        var writing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), collection, async (command, ct) =>
        {
            if (command.GetValue("findAndModify", "").AsString == collection &&
                writing.TrySetResult(command["query"]["_id"].AsString))
            {
                await release.Task.WaitAsync(ct);
            }

            return await mongo.ExecuteAsync(command, ct);
        });

        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var creating = players.CreateAsync(token);
        string pendingId;
        try
        {
            await Task.WhenAny(writing.Task, creating).WaitAsync(token);
            if (creating.IsCompleted)
            {
                await creating;
                throw new Exception("首写确认前已返回 Player。");
            }

            pendingId = await writing.Task.WaitAsync(token);
            await logic.InvokeAsync(() =>
            {
                if (creating.IsCompleted || entities.Find(pendingId) != null || routers.Contains(router, pendingId))
                {
                    throw new Exception($"首写等待期间 Player {pendingId} 已返回、可见或获 Router 确认。");
                }

                return Task.CompletedTask;
            }, token);
        }
        finally
        {
            release.TrySetResult();
        }

        var first = await creating.WaitAsync(token);
        var firstSoul = await logic.InvokeAsync(() => Task.FromResult(first.SoulId), token);
        var second = await players.CreateAsync(token);
        var secondSoul = await logic.InvokeAsync(() => Task.FromResult(second.SoulId), token);
        if (first.Id != pendingId ||
            first.Id == second.Id ||
            firstSoul == secondSoul ||
            firstSoul == first.Id ||
            secondSoul == second.Id ||
            !IdText.IsValid(firstSoul) ||
            !IdText.IsValid(secondSoul))
        {
            throw new Exception("首写 ID 应与首个角色一致，两个角色应各有独立的 BaseId 和 SoulId。");
        }

        foreach (var (player, soulId) in new[] { (first, firstSoul), (second, secondSoul) })
        {
            var id = player.Id;
            await entities.DestroyAsync(id, token);
            var restored = await players.LoadAsync(id, token);
            await logic.InvokeAsync(() =>
            {
                if (ReferenceEquals(restored, player) ||
                    restored.Id != id ||
                    restored.SoulId != soulId ||
                    entities.Find(id) != restored ||
                    !routers.Contains(router, id))
                {
                    throw new Exception($"Player {id} 读档后应以原 BaseId 和 SoulId 重新登记。");
                }

                return Task.CompletedTask;
            }, token);
        }
    }
}
