namespace TGame.Server.Engine;

public sealed class SceneSinglePoints(LogicThread logic, SceneInstances scenes, EntityManager entities)
{
    public Task<SceneInstance> OpenAsync(SceneKind kind, Func<string, SceneInstance, SinglePointBase> factory,
        CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return logic.InvokeAsync(async () =>
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var scene = scenes.Create(kind);
            scene.Opening = opening;
            SinglePointBase? point = null;
            try
            {
                point = await entities.CreateAsync(id => factory(id, scene), opening.Token);
                opening.Token.ThrowIfCancellationRequested();
                scene.Entry = point;
                return scene;
            }
            catch
            {
                // 与激活竞争的关闭可能已经取消创建，但实体仍已登记成功。
                await DestroyAndRemoveAsync(scene, point);
                throw;
            }
            finally
            {
                scene.Opening = null;
            }
        }, stop);
    }

    public Task CloseAsync(SceneInstance scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return logic.IsCurrent ? CloseOnLogicThreadAsync(scene) : logic.InvokeAsync(() => CloseOnLogicThreadAsync(scene));
    }

    private Task CloseOnLogicThreadAsync(SceneInstance scene)
    {
        if (!ReferenceEquals(scenes.Find(scene.Id), scene))
        {
            return Task.CompletedTask;
        }

        if (scene.Closing is { } pending)
        {
            return pending.Task.Unwrap();
        }

        if (scene.Opening is { } opening)
        {
            // 创建任务持有可能已激活的实体，由它完成回滚并通知所有关闭方。
            var closing = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            scene.Closing = closing;
            return Task.WhenAll(opening.CancelAsync(), closing.Task.Unwrap());
        }

        var point = scene.Entry;
        scene.Entry = null;
        return DestroyAndRemoveAsync(scene, point);
    }

    private Task DestroyAndRemoveAsync(SceneInstance scene, SinglePointBase? point)
    {
        var closing = scene.Closing ??= new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var destruction = FinishAsync();
        closing.SetResult(destruction);
        return destruction;

        async Task FinishAsync()
        {
            try
            {
                var residents = scene.SnapshotMembers();
                var tasks = new List<Task>(residents.Length + 1);
                if (point is not null)
                {
                    var active = entities.Find(point.Id);
                    if (active is null || active == point)
                    {
                        tasks.Add(entities.DestroyAsync(point.Id));
                    }
                }

                foreach (var member in residents)
                {
                    if (member.Scene == scene && entities.Find(member.Id) == member)
                    {
                        tasks.Add(entities.DestroyAsync(member.Id));
                    }
                }

                await Task.WhenAll(tasks);
            }
            finally
            {
                scene.Opening = null;
                scene.Closing = null;
                scenes.Close(scene);
            }
        }
    }
}
