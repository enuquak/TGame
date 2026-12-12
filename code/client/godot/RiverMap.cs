using Godot;

namespace TGame.Client.Desktop;

public partial class RiverMap : Control
{
    private enum Icon
    {
        Farmer, Side, Back, Tree, House, Gate, Sprout, Radish, Tower,
        Keeper, Monster, Fish, Reeds, Mine, Ore, Jar, Pack, Can,
        Pond, Fence, Bush, Sign, Beans, Flowers, Post, Stones, Pine
    }

    private const int Cell = 72;
    private readonly Texture2D meadow = GD.Load<Texture2D>("res://art/meadow.png");
    private readonly Texture2D slate = GD.Load<Texture2D>("res://art/slate.png");
    private readonly Texture2D field = GD.Load<Texture2D>("res://art/fieldkit.png");
    private readonly Texture2D village = GD.Load<Texture2D>("res://art/village.png");
    private readonly Texture2D garden = GD.Load<Texture2D>("res://art/garden.png");
    private readonly Dictionary<string, SceneEntity> before = [];
    private GameSession game = null!;
    private SceneSnapshot? frame;
    private Vector2 camera;
    private float progress;

    public WorldOutlineView? Outline { get; set; }
    public bool Spotlight { get; set; }
    public Vector2I Facing { get; set; } = new(0, -1);
    public Vector2I Target => new((int)frame!.Self.X + Facing.X, (int)frame.Self.Y + Facing.Y);

    public void Present(GameSession session)
    {
        game = session;
        if (frame != session.View)
        {
            before.Clear();
            if (frame?.Version == session.View.Version && frame.MineFloor == session.View.MineFloor)
            {
                foreach (var actor in frame.Entities)
                {
                    before[actor.Id] = actor;
                }
                ObserveHits(frame, session.View);
                var moving = session.View.Entities.Any(Moved);
                progress = moving ? 0 : 1;
            }
            else
            {
                hits.Clear();
                Facing = new Vector2I(0, -1);
                progress = 1;
            }
            frame = session.View;
        }
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (IsVisibleInTree() && (progress < 1 || hits.Count > 0))
        {
            hits.RemoveAll(hit => hit.Age >= 1);
            progress = Mathf.Min(1, progress + (float)delta * 1000 / GameSession.SampleMilliseconds);
            QueueRedraw();
        }
    }

    public SceneEntity? Pick(Vector2 point)
    {
        const int radius = Cell / 2;
        var hit = point + new Vector2(0, 20);
        float Distance(SceneEntity row) => hit.DistanceSquaredTo(camera + Animated(row) * Cell);
        return frame!.Entities
            .Where(row => row.Kind != ActorKind.Player && Distance(row) <= radius * radius)
            .MinBy(Distance);
    }

    public bool Hits(Vector2 point, int x, int y) =>
        point.DistanceSquaredTo(CellAt(x, y) - new Vector2(0, 20)) <= Cell * Cell / 4;

    private static Vector2 PositionOf(SceneEntity actor) => new((float)actor.X, -(float)actor.Y);

    private bool Moved(SceneEntity actor) =>
        before.TryGetValue(actor.Id, out var old) && (old.X != actor.X || old.Y != actor.Y);

    private Vector2 Animated(SceneEntity actor)
    {
        var position = PositionOf(actor);
        return before.TryGetValue(actor.Id, out var start) ? PositionOf(start).Lerp(position, progress) : position;
    }

    private Vector2 CellAt(int x, int y) => camera + new Vector2(x, -y) * Cell;
    private Vector2 CellAt(Admission.MapPoint cell) => CellAt(cell.X, cell.Y);

    public override void _Draw()
    {
        if (frame == null)
        {
            return;
        }
        var entry = game.Entry;
        camera = (Size / 2 - Animated(frame.Self) * Cell).Round();
        DrawGround();

        if (entry.FarmPoint is { } farm)
        {
            Stamp(Icon.House, CellAt(farm), 136);
            if (game.DistanceSquared(farm.X, farm.Y) > 0)
            {
                Caption(CellAt(farm) + new Vector2(0, 34), "河湾农舍");
            }
        }
        if (entry.GatePoint is { } gate && !frame.InLowerMine)
        {
            if (!entry.IsYard && game.Chapter?.Target == (game.InWorld ? "entrance" : "return"))
            {
                Highlight(CellAt(gate));
            }
            Stamp(entry.IsYard ? Icon.Gate : Icon.Mine, CellAt(gate), 98);
            if (game.DistanceSquared(gate.X, gate.Y) > 0)
            {
                Caption(CellAt(gate) + new Vector2(0, 35), game.InWorld ? "暗泉矿洞" : "返回河湾");
            }
        }
        if (entry.IsYard)
        {
            DrawYard();
        }
        if (Outline != null)
        {
            DrawBlocks(Outline);
        }
        if (frame.Combat?.Warning is { } warning)
        {
            var center = CellAt(warning.X, warning.Y);
            DrawCircle(center, warning.Radius * Cell, new Color("e740386b"));
            DrawCircle(center, warning.Radius * Cell, new Color("ffda84"), false, 4);
        }

        foreach (var actor in frame.Entities)
        {
            if (actor.Id != frame.Self.Id)
            {
                DrawActor(actor);
            }
        }
        DrawActor(frame.Self);
        DrawHits();
        if (Spotlight)
        {
            DrawCircle(Size / 2, 155, new Color("ffec8b42"));
            DrawCircle(Size / 2, 108, new Color("fff7bc33"));
        }
    }

    private void DrawBlocks(WorldOutlineView outline)
    {
        var legend = new Vector2(150, 162);
        foreach (var block in outline.Blocks)
        {
            bool current = block.Id == outline.CurrentBlock;
            var start = new Vector2(block.MinX - 0.5f, -block.MaxY + 0.5f);
            var span = new Vector2(block.MaxX - block.MinX, block.MaxY - block.MinY);
            var area = new Rect2(camera + start * Cell, span * Cell);
            DrawRect(area, current ? new Color("78e7ff24") : new Color("23384a30"));
            DrawRect(area, current ? new Color("fff3a6") : new Color("347b92"), false, 3);
            var text = $"{(current ? "所在块" : "邻块")} #{block.Id}  {block.Host}  ·  {block.Epoch}";
            Caption(legend, text, current);
            legend.Y += 23;
        }
    }

    private void Highlight(Vector2 center)
    {
        DrawCircle(center, 39, new Color("ffdf575c"));
        DrawCircle(center, 40, new Color("ffe784"), false, 3);
        Caption(center - new Vector2(0, 68), "◆ 目标", true);
    }

    private void DrawActor(SceneEntity actor)
    {
        bool self = actor.Id == frame!.Self.Id;
        var position = camera + Animated(actor) * Cell;
        var icon = actor.Kind switch
        {
            ActorKind.Player => Icon.Farmer,
            ActorKind.Npc => Icon.Keeper,
            ActorKind.Monster => Icon.Monster,
            ActorKind.Tree => Icon.Pine,
            ActorKind.Grass => Icon.Reeds,
            ActorKind.Fish or ActorKind.Fishing => Icon.Fish,
            ActorKind.Ladder or ActorKind.Descent => Icon.Mine,
            _ => Icon.Ore
        };
        if (self)
        {
            icon = Facing.X != 0 ? Icon.Side : Icon.Farmer;
            if (Facing.Y > 0)
            {
                icon = Icon.Back;
            }
        }

        int size = icon switch
        {
            Icon.Pine => 116,
            Icon.Reeds or Icon.Fish or Icon.Ore => 64,
            _ => 78
        };
        var name = actor.Hp.HasValue ? $"{actor.Name}  {actor.Hp}" : actor.Name;
        if (!self && actor.Kind == ActorKind.Player && game.DistanceSquared(actor.X, actor.Y) == 0)
        {
            // 同格时让其他玩家稍微错开，角色实际坐标仍以快照为准。
            position.X -= Cell;
        }
        var body = position;
        if (Moved(actor))
        {
            body.Y -= Mathf.Sin(progress * Mathf.Pi) * 6;
        }
        if (game.IsObjective(actor))
        {
            Highlight(position);
        }
        if (game.IsGuide(actor) && game.Chapter!.LampLit)
        {
            DrawCircle(position + new Vector2(23, -42), 12, new Color("ffec85"));
        }
        Stamp(icon, body, size, self && Facing.X < 0);
        if (self || actor.Kind == ActorKind.Player || game.DistanceSquared(actor.X, actor.Y) > 0)
        {
            Caption(position + new Vector2(0, 34), name, self);
        }
    }

    private void Stamp(Icon icon, Vector2 center, int size, bool flip = false)
    {
        var texture = icon switch
        {
            < Icon.Keeper => field,
            < Icon.Pond => village,
            _ => garden
        };
        int index = (int)icon % 9;
        int side = texture.GetWidth() / 3;
        var source = new Rect2(index % 3 * side, index / 3 * side, side, side);

        if (texture == garden)
        {
            int row = index / 3;
            int height = row == 2 ? texture.GetHeight() - 800 : 400;
            source = new Rect2(index % 3 * side, row * 400, side, height);
        }
        if (icon is not (Icon.Pond or Icon.Fence or Icon.Flowers or Icon.Stones))
        {
            DrawSetTransform(center + new Vector2(0, 12), 0, new Vector2(1, 0.32f));
            DrawCircle(Vector2.Zero, size * 0.35f, new Color("16382455"));
        }
        DrawSetTransform(center.Round(), 0, new Vector2(flip ? -1 : 1, 1));
        DrawTextureRectRegion(texture, new Rect2(-size / 2, 17 - size, size, size), source);
        DrawSetTransform(Vector2.Zero);
    }

    private void Caption(Vector2 point, string text, bool self = false)
    {
        var font = GetThemeDefaultFont();
        if (point.X < 0 || point.X > Size.X)
        {
            return;
        }
        point.X = Mathf.Clamp(point.X, 112, Size.X - 112);
        var start = (point - new Vector2(112, 0)).Round();
        var color = self ? new Color("ffde73") : new Color("fff9df");
        DrawStringOutline(font, start, text, HorizontalAlignment.Center, 224, 16, 5, new Color("162f29"));
        DrawString(font, start, text, HorizontalAlignment.Center, 224, 16, color);
    }
}
