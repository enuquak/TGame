using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    internal Action<ConfirmedDungeonCleared>? PublishClear { get; set; }
    private IReadOnlyList<SceneMonster> waveMonsters = [];
    private IReadOnlyList<EncounterWave> waves = [];
    private TaskCompletionSource waveCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool IsWaveMember(SceneMonster monster) => waveMonsters.Contains(monster);

    internal EncounterProgress? Encounter => waves.Count == 0 ? null : new EncounterProgress
    {
        Wave = Properties.ActiveWave,
        TotalWaves = waves.Count,
        ChallengeId = Properties.ChallengeId,
        Completed = Properties.EncounterCompleted
    };

    // 剧情按出生 key 匹配，只在权威末击调用；同一实体的回执重放不进入此处。
    partial void OnConfirmedMonsterDeath(PlayerSoul attacker, SceneMonster monster);

    internal void OnMonsterDeath(PlayerSoul attacker, SceneMonster monster)
    {
        if (waveMonsters.Contains(monster) && waveMonsters.All(member => member.Hp == 0))
        {
            if (!Properties.EncounterCompleted && Properties.ActiveWave == waves.Count)
            {
                Properties.EncounterCompleted = true;
                Properties.ClearedBy = attacker.BaseId;
                if (Properties.HasPartyCode)
                {
                    // 固定通关瞬间的在场队友，之后离队或重放都不改变奖励归属。
                    foreach (var member in Scene.SnapshotMembers().OfType<PlayerSoul>())
                    {
                        if (member.BaseId != attacker.BaseId && IsCombatMember(member))
                        {
                            Properties.ClearTeammates[member.BaseId] = true;
                        }
                    }
                }
                ReplayClear();
            }
            waveCleared.TrySetResult();
        }
        if (!monster.DeathCredited)
        {
            OnConfirmedMonsterDeath(attacker, monster);
        }
    }

    internal void ReplayClear()
    {
        if (!Properties.EncounterCompleted || !Properties.HasClearedBy)
        {
            return;
        }
        Publish(Properties.ClearedBy);
        foreach (var member in Properties.ClearTeammates.Keys)
        {
            Publish(member);
        }

        void Publish(string member) => PublishClear?.Invoke(new ConfirmedDungeonCleared
        {
            EventId = Properties.HasChallengeId ? Properties.ChallengeId : Scene.Id,
            BaseId = member, DungeonKey = Properties.DefinitionName, SceneId = Scene.Id
        });
    }

    internal async Task InitializeEncounterAsync(SceneDefinition definition, IReadOnlyList<EncounterWave> plan,
        EntityManager entities, CancellationToken stop)
    {
        if (Properties.ActiveWave == 0)
        {
            Properties.DefinitionName = definition.Name;
            await PublishWaveAsync(plan, 0, entities, stop);
            return;
        }

        if (Properties.DefinitionName != definition.Name || Properties.ActiveWave < 1 || Properties.ActiveWave > plan.Count)
        {
            throw new InvalidDataException("场景快照与波次编排不符。");
        }

        // 场景成员留在原实例。接手的 SinglePoint 按出生 key 重建索引与本地等待信号。
        var monsters = Scene.SnapshotMembers().OfType<SceneMonster>().ToDictionary(monster => monster.Spawn.Key);
        waveMonsters = plan[Properties.ActiveWave - 1].Spawns.Select(spawn => monsters[spawn.Key]).ToArray();
        waves = plan;
        waveCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (waveMonsters.All(monster => monster.Hp == 0))
        {
            waveCleared.TrySetResult();
            ReplayClear();
        }
    }

    internal async Task RunWavesAsync(EntityManager entities, CancellationToken stop)
    {
        while (Properties.ActiveWave < waves.Count)
        {
            await waveCleared.Task.WaitAsync(stop);
            await PublishWaveAsync(waves, Properties.ActiveWave, entities, stop);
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
            Properties.ActiveWave = index + 1;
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
