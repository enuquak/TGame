using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    private IReadOnlyList<SceneMonster> waveMonsters = [];
    private IReadOnlyList<EncounterWave> waves = [];
    private int waveIndex;
    private TaskCompletionSource waveCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal EncounterProgress? Encounter => waves.Count == 0 ? null : new EncounterProgress
    {
        Wave = waveIndex + 1,
        TotalWaves = waves.Count,
        Completed = waveIndex + 1 == waves.Count && waveCleared.Task.IsCompleted
    };

    // 剧情按出生 key 匹配，只在权威末击调用；同一实体的回执重放不进入此处。
    partial void OnConfirmedMonsterDeath(PlayerSoul attacker, SceneMonster monster);

    internal void OnMonsterDeath(PlayerSoul attacker, SceneMonster monster)
    {
        if (waveMonsters.Contains(monster) && waveMonsters.All(member => member.Hp == 0))
        {
            waveCleared.TrySetResult();
        }
        OnConfirmedMonsterDeath(attacker, monster);
    }

    internal async Task RunWavesAsync(EntityManager entities, CancellationToken stop)
    {
        while (waveIndex + 1 < waves.Count)
        {
            await waveCleared.Task.WaitAsync(stop);
            await PublishWaveAsync(waves, waveIndex + 1, entities, stop);
        }
        await Task.Delay(Timeout.InfiniteTimeSpan, stop);
    }

    internal async Task PublishWaveAsync(IReadOnlyList<EncounterWave> plan, int index, EntityManager entities, CancellationToken stop)
    {
        var members = new List<SceneMonster>();
        try
        {
            foreach (var spawn in plan[index].Spawns)
            {
                members.Add(await entities.CreateAsync(id => CreateMonster(id, spawn), stop));
            }

            stop.ThrowIfCancellationRequested();
            if (Scene.Entry != this)
            {
                throw new InvalidOperationException("副本实例已关闭。");
            }

            // 注册期间怪物尚未进入 AOI。全部成功后在同一逻辑线程轮次发布成员与波号。
            foreach (var monster in members)
            {
                monster.Attach(Scene);
            }
            waves = plan;
            waveIndex = index;
            waveMonsters = members;
            waveCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        catch
        {
            await Task.WhenAll(members.Select(monster => entities.DestroyAsync(monster.Id)));
            throw;
        }
    }
}
