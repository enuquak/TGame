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
        if (scene.FindMember(request.TargetId) is not SceneMonster monster ||
            monster.Scene != scene ||
            !scene.VisibleTo(player.Id).Contains(monster))
        {
            result.Reason = "target_unavailable";
        }
        else if (monster.State.Hp == 0)
        {
            result.Reason = "dead";
            result.Dead = true;
            result.MaxHp = rules.MonsterMaxHp;
        }
        else if (Math.Abs((long)player.X - monster.X) + Math.Abs((long)player.Y - monster.Y) > rules.AttackRange)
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
            lastAttack = now;
            result.Accepted = true;
            result.Hit = true;
            monster.State.Hp = Math.Max(0, monster.State.Hp - rules.AttackDamage);
            result.Hp = monster.State.Hp;
            result.MaxHp = rules.MonsterMaxHp;
            result.Dead = result.Hp == 0;
            result.Reason = "hit";
        }

        attackSequence = request.Sequence;
        receipts.Add(request.Sequence, result);
        return result;
    }
}
