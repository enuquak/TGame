using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    private readonly SemaphoreSlim retryGate = new(1, 1);

    internal async Task RetryWaveAsync(PlayerSoul player, RetryChallengeWave request, EntityManager entities, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId) || string.IsNullOrWhiteSpace(request.RetryToken))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing wave retry identity."));
        }
        var controller = player.Controller;
        var binding = $"{request.Version}/{request.RetryToken}";
        void CheckVisit()
        {
            if (Scene.Entry != this || !IsCombatMember(player) || player.Visit.Version != request.Version || player.Controller != controller)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Challenge visit changed."));
            }
        }

        await retryGate.WaitAsync(stop);
        try
        {
            CheckVisit();
            if (Properties.WaveRetries.TryGetValue(request.RequestId, out var previous))
            {
                if (previous != binding)
                {
                    throw new RpcException(new Status(StatusCode.AlreadyExists, "Retry request already used."));
                }
                return;
            }
            if (!IsDown(player) || Properties.RetryToken != request.RetryToken || Properties.EncounterCompleted || waveCleared.Task.IsCompleted)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Wave attempt is not retryable."));
            }

            var old = waveMonsters;
            var next = new List<SceneMonster>();
            try
            {
                // 先注册全套新实体；完成前旧实体和倒地快照保持可读。
                foreach (var member in old)
                {
                    next.Add(await entities.CreateAsync(id => new SceneMonster(id, member.Spawn, this), stop));
                }
                stop.ThrowIfCancellationRequested();
                CheckVisit();
            }
            catch
            {
                await Task.WhenAll(next.Select(monster => entities.DestroyAsync(monster.Id)));
                throw;
            }

            // 同一逻辑帧替换当前波，不唤醒清波信号。旧实体 ID 不能命中新一轮。
            var cleanup = old.Select(monster => entities.DestroyAsync(monster.Id)).ToArray();
            foreach (var monster in next)
            {
                var state = Properties.Monsters[monster.Spawn.Key];
                state.DeathCredited |= state.Hp == 0;
                state.X = monster.Spawn.X;
                state.Y = monster.Spawn.Y;
                state.Hp = monster.MaxHp;
                state.Returning = false;
                state.WarningEnd = 0;
                state.NextStrike = 0;
                monster.Attach(Scene);
            }
            waveMonsters = next;
            Properties.ChallengeHp = PlayerMaxHp;
            Properties.RetryToken = string.Empty;
            Properties.WaveRetries.Add(request.RequestId, binding);
            player.Visit.ResetWavePosition();
            await Task.WhenAll(cleanup);
            CheckVisit();
        }
        finally
        {
            retryGate.Release();
        }
    }
}
