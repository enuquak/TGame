using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class EntityManagerChecks
{
    internal static Task RunAsync(TimeSpan timeout) => CheckAsync().WaitAsync(timeout);

    private static async Task CheckAsync()
    {
        CheckApi();
        using var firstLog = new GameLog();
        using var secondLog = new GameLog();
        await using var first = IocChecks.CreateProvider(firstLog, 1);
        await using var second = IocChecks.CreateProvider(secondLog, 2);

        var firstManager = first.GetRequiredService<EntityManager>();
        var secondManager = second.GetRequiredService<EntityManager>();
        if (!ReferenceEquals(firstManager, first.GetRequiredService<EntityManager>()))
        {
            throw new Exception("The same root must resolve the same EntityManager.");
        }

        if (ReferenceEquals(firstManager, secondManager))
        {
            throw new Exception("Independent roots share an EntityManager.");
        }

        var firstLogicThread = first.GetRequiredService<LogicThread>();
        var secondLogicThread = second.GetRequiredService<LogicThread>();
        firstLogicThread.Start();
        secondLogicThread.Start();

        var pending = await firstLogicThread.InvokeAsync(() =>
            Task.FromResult(firstManager.BeginCreation(id => new ProbeEntity(id))));
        var activeId = await secondLogicThread.InvokeAsync(() =>
        {
            CheckActivationRejected(secondManager, pending);
            return Task.FromResult(CheckLifecycle(secondManager));
        });

        await firstLogicThread.InvokeAsync(() =>
        {
            if (firstManager.Find(activeId) is not null)
            {
                throw new Exception("An active entity was visible in another root.");
            }

            firstManager.Activate(pending, Registration(pending));
            if (!ReferenceEquals(firstManager.Find(pending.Id), pending))
            {
                throw new Exception("The owning root lost its original creation request.");
            }

            return Task.CompletedTask;
        });

        Console.WriteLine("PASS E03 entity creation, activation, rollback and root-container isolation.");
    }

    private static string CheckLifecycle(EntityManager manager)
    {
        var pending = manager.BeginCreation(id => new ProbeEntity(id));
        var aborted = manager.BeginCreation(id => new ProbeEntity(id));
        if (!IdText.IsValid(pending.Id) ||
            !IdText.IsValid(aborted.Id) ||
            pending.Id == aborted.Id)
        {
            throw new Exception("Separate creation requests must receive distinct valid IDs.");
        }

        if (manager.Find(pending.Id) is not null || manager.Find(aborted.Id) is not null)
        {
            throw new Exception("A pending entity was visible before activation.");
        }

        // 仅持有相同 ID 不能替代创建请求中的原始实例。
        CheckActivationRejected(manager, new ProbeEntity(pending.Id));
        manager.StopCreation(aborted);
        if (manager.Find(aborted.Id) is not null)
        {
            throw new Exception("Rolling back a creation published its entity.");
        }

        CheckActivationRejected(manager, aborted);
        manager.Activate(pending, Registration(pending));
        if (!ReferenceEquals(manager.Find(pending.Id), pending) || manager.Find(aborted.Id) is not null)
        {
            throw new Exception("Only the activated instance should be visible after rollback.");
        }

        return pending.Id;
    }

    private static RouterEntityChange Registration(EntityBase entity) => new() { EntityId = entity.Id, RegistrationId = "1" };

    private static void CheckActivationRejected(EntityManager manager, EntityBase entity)
    {
        try
        {
            manager.Activate(entity, Registration(entity));
        }
        catch (InvalidOperationException)
        {
            if (manager.Find(entity.Id) is not null)
            {
                throw new Exception($"Rejected activation made entity {entity.Id} visible.");
            }

            return;
        }

        throw new Exception($"Activated entity {entity.Id} without its original pending request.");
    }

    private static void CheckApi()
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var constructor = typeof(EntityBase).GetConstructor(instance, null, [typeof(string)], null);
        var id = typeof(EntityBase).GetProperty(nameof(EntityBase.Id));
        if (constructor?.IsFamily != true || id is not { CanRead: true, CanWrite: false })
        {
            throw new Exception("EntityBase must have a protected ID constructor and a read-only public ID.");
        }

        var manager = typeof(EntityManager);
        if (manager.GetMethod(nameof(EntityManager.Find), [typeof(string)]) is null)
        {
            throw new Exception("EntityManager.Find must be public.");
        }

        foreach (var method in manager.GetMethods(instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            var changesCreation = method.Name is nameof(EntityManager.BeginCreation)
                or nameof(EntityManager.Activate) or nameof(EntityManager.StopCreation);
            if (changesCreation && !method.IsAssembly)
            {
                throw new Exception($"EntityManager.{method.Name} must be internal.");
            }
        }
    }

    private sealed class ProbeEntity(string id) : EntityBase(id)
    {
    }
}
