using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class SceneSinglePoint
{
    private int PlayerMaxHp => Scene.Space.ChallengePlayerMaxHp;

    internal bool IsCombatOwner(PlayerSoul player) => Yard == null && Properties.HasChallengeId &&
        Properties.ChallengeOwner == player.BaseId && player.Scene == Scene && player.Visit.SceneId == Scene.Id;

    private int PlayerHp => Properties.HasChallengeHp ? Math.Min(Properties.ChallengeHp, PlayerMaxHp) : PlayerMaxHp;
    internal bool IsDown(PlayerSoul player) => IsCombatOwner(player) && PlayerHp == 0;

    internal ChallengeCombat? ReadCombat(PlayerSoul player)
    {
        if (!IsCombatOwner(player))
        {
            return null;
        }
        var result = new ChallengeCombat
        {
            Hp = PlayerHp, MaxHp = PlayerMaxHp, Down = PlayerHp == 0,
            Warning = waveMonsters.Where(monster => monster.Floor == player.Floor)
                .Select(monster => monster.Warning).FirstOrDefault(warning => warning != null)
        };
        if (result.Down)
        {
            if (Properties.RetryToken.Length == 0)
            {
                Properties.RetryToken = Guid.NewGuid().ToString("N");
            }
            result.RetryToken = Properties.RetryToken;
        }
        return result;
    }

    internal void SettleDueStrike(TimeProvider clock)
    {
        if (!Properties.HasChallengeId)
        {
            return;
        }
        foreach (var monster in waveMonsters)
        {
            if (monster.Hp > 0 && monster.WarningDue(clock))
            {
                monster.TickStrike(this, clock);
            }
        }
    }

    internal void HitOwner(int damage) => Properties.ChallengeHp = Math.Max(0, PlayerHp - damage);
}

public sealed partial class SceneMonster
{
    internal StrikeWarning? Warning => Hp > 0 && State.WarningEnd > 0 && Spawn.Monster?.HeavyStrike is { } strike
        ? new StrikeWarning { X = State.AimX, Y = State.AimY, EndsAt = State.WarningEnd, Radius = strike.Radius }
        : null;

    internal bool WarningDue(TimeProvider clock) => State.WarningEnd > 0 && State.WarningEnd <= clock.GetUtcNow().ToUnixTimeMilliseconds();

    internal bool TickStrike(SceneSinglePoint point, TimeProvider clock)
    {
        if (!point.Properties.HasChallengeId || Spawn.Monster?.HeavyStrike is not { } strike)
        {
            return false;
        }

        long now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var owner = point.Scene.SnapshotMembers().OfType<PlayerSoul>().FirstOrDefault(player => player.Floor == Floor && point.IsCombatOwner(player));
        if (State.WarningEnd > 0)
        {
            if (now >= State.WarningEnd)
            {
                // 先消费预警，再按此刻权威坐标结算；重复 tick 不能重放。
                State.WarningEnd = 0;
                State.NextStrike = now + strike.CooldownMs;
                if (owner != null && InCircle(owner, State.AimX, State.AimY, strike.Radius))
                {
                    point.HitOwner(strike.Damage);
                }
            }
            return true;
        }

        if (owner != null && !point.IsDown(owner) && now >= State.NextStrike &&
            InCircle(owner, X, Y, point.Scene.Space.MonsterSenseRadius))
        {
            State.AimX = owner.X;
            State.AimY = owner.Y;
            State.WarningEnd = now + strike.WindupMs;
        }
        return true;
    }

    private static bool InCircle(PlayerSoul player, int x, int y, long radius)
    {
        long dx = (long)player.X - x;
        long dy = (long)player.Y - y;
        return Math.Abs(dx) <= radius && Math.Abs(dy) <= radius && dx * dx + dy * dy <= radius * radius;
    }
}
