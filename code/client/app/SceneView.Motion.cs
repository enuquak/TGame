namespace TGame.Client;

public partial class SceneView
{
    private sealed record Pose(string Motion, SceneEntity Actor, long Until);
    private readonly Dictionary<string, Pose> poses = new(StringComparer.Ordinal);

    private void Play(string motion, SceneEntity actor)
    {
        poses[actor.Id] = new Pose(motion, actor, Environment.TickCount64 + 700);
    }

    private void ObserveFrame(SceneSnapshot previous, SceneSnapshot next)
    {
        long now = Environment.TickCount64;
        foreach (var (id, pose) in poses)
        {
            if (pose.Until <= now)
            {
                poses.Remove(id);
            }
        }

        var before = previous.Entities.ToDictionary(actor => actor.Id);
        foreach (var actor in next.Entities)
        {
            if (!before.TryGetValue(actor.Id, out var old))
            {
                continue;
            }

            if (actor.Hp < old.Hp)
            {
                Play("hit", actor);
            }
            else if (actor.X != old.X || actor.Y != old.Y)
            {
                if (!poses.TryGetValue(actor.Id, out var pose) || pose.Motion == "walk")
                {
                    Play("walk", actor);
                }
            }
        }

        foreach (var id in next.Deaths)
        {
            if (before.TryGetValue(id, out var fallen))
            {
                deathMessage = $"{fallen.Name} 已倒下。";
                Play("death", fallen);
            }
        }
    }
}
