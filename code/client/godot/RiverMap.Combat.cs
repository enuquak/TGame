using Godot;

namespace TGame.Client.Desktop;

public partial class RiverMap
{
    private sealed record Hit(Vector2 CellPosition, string Caption, bool Fallen)
    {
        private readonly ulong started = Time.GetTicksMsec();
        public float Age => (Time.GetTicksMsec() - started) / 600f;
    }

    private readonly List<Hit> hits = [];

    private void ObserveHits(SceneSnapshot old, SceneSnapshot next)
    {
        if (old.Combat is { } was && next.Combat is { } now && now.Hp < was.Hp)
        {
            hits.Add(new Hit(PositionOf(next.Self), $"-{was.Hp - now.Hp}", now.Down));
        }
        foreach (var actor in next.Entities)
        {
            if (actor.Hp > 0 && before.TryGetValue(actor.Id, out var previous) && actor.Hp < previous.Hp)
            {
                hits.Add(new Hit(PositionOf(actor), $"-{previous.Hp - actor.Hp}", false));
            }
        }
        foreach (var id in next.Deaths)
        {
            if (before.TryGetValue(id, out var defeated))
            {
                hits.Add(new Hit(PositionOf(defeated), $"{defeated.Name} 已倒下", true));
            }
        }
    }

    private void DrawHits()
    {
        foreach (var hit in hits)
        {
            float t = hit.Age;
            var center = camera + hit.CellPosition * Cell - new Vector2(0, 24);
            var spark = hit.Fallen ? new Color("ffe381") : new Color("ff8a61");
            spark.A = Mathf.Max(0, 1 - t);
            for (int i = 0; i < 8; i++)
            {
                var ray = Vector2.Right.Rotated(i * Mathf.Tau / 8 + 0.2f);
                var end = center + ray * (18 + t * 46) + Vector2.Down * (48 * t * t);
                DrawLine(end - ray * 10, end, spark, 4);
            }
            Caption(center - new Vector2(0, 36 + 34 * t), hit.Caption, true);
        }
    }
}
