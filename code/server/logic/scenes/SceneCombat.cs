using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneVisit
{
    // 与进场版本同寿命。重发旧请求时返回当时的结果，包括拒绝结果。
    private readonly Dictionary<long, AttackResult> receipts = [];
    private long attackSequence;
    private long? lastAttack;

    internal AttackResult Attack(PlayerSoul player, AttackTarget request, TimeProvider clock)
    {
        logic.VerifyAccess();
        if (request.Sequence <= 0 || !IdText.IsValid(request.TargetId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Expected a target ID and positive attack sequence."));
        }

        if (receipts.TryGetValue(request.Sequence, out var previous))
        {
            if (previous.TargetId != request.TargetId)
            {
                throw Conflict("Attack sequence is bound to another target.");
            }
            return previous;
        }

        var result = new AttackResult { Sequence = request.Sequence, TargetId = request.TargetId };
        if (request.Sequence <= attackSequence)
        {
            result.Reason = "stale_sequence";
            return result;
        }

        var scene = player.Scene!;
        var rules = scene.Space;
        long now = clock.GetTimestamp();
        if (scene.Entry is SceneSinglePoint point && point.IsDown(player))
        {
            result.Reason = "down";
        }
        else if (scene.FindMember(request.TargetId) is not SceneMonster monster || monster.Scene != scene || monster.Floor != player.Floor)
        {
            result.Reason = "target_unavailable";
        }
        else if (monster.Hp == 0 && InReach(player, monster, rules))
        {
            result.Reason = "dead";
            result.Dead = true;
            result.MaxHp = monster.MaxHp;
        }
        else if (!scene.VisibleTo(player.Id).Contains(monster))
        {
            result.Reason = "target_unavailable";
        }
        else if (!InReach(player, monster, rules))
        {
            result.Reason = "out_of_range";
        }
        else if (lastAttack is { } last &&
            clock.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(rules.AttackIntervalMilliseconds))
        {
            result.Reason = "cooldown";
        }
        else
        {
            result.Accepted = true;
            result.Hit = true;
            bool credited = monster.DeathCredited;
            monster.TakeHit(player, player.BaseAttack);
            lastAttack = now;
            result.Hp = monster.Hp;
            result.MaxHp = monster.MaxHp;
            result.Dead = result.Hp == 0;
            if (result.Dead)
            {
                result.RepeatDeath = credited;
                result.KilledSceneId = scene.Id;
                result.KilledSpawn = monster.Spawn.Key;
            }
            result.Reason = result.Dead ? "killed" : "hit";
        }

        attackSequence = request.Sequence;
        receipts.Add(request.Sequence, result);
        return result;
    }

    private static bool InReach(PlayerSoul player, SceneMonster monster, SceneSpaceOptions rules) =>
        Math.Abs((long)player.X - monster.X) + Math.Abs((long)player.Y - monster.Y) <= rules.AttackRange;
}

public sealed partial class SceneMonster
{
    internal bool DeathCredited => State.DeathCredited;

    internal void TakeHit(PlayerSoul attacker, int damage)
    {
        if (Scene == null || Hp <= 0)
        {
            return;
        }

        if ((Scene.Entry as SceneSinglePoint)?.Hosting?.RequireLocal(X, Y) == false)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "World combat block is being recalled."));
        }

        State.Hp = Math.Max(0, Hp - damage);
        if (Hp == 0)
        {
            Target = null;
            Intent = MonsterIntent.Wait;
            Status = NodeStatus.Success;
            RefreshVisibility(terminal: true);
            NotifyDeath(attacker);
            State.DeathCredited = true;
        }
    }
}
