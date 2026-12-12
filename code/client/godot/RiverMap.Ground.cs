using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class RiverMap
{
    private void DrawGround()
    {
        const int patch = 512;
        var entry = game.Entry;
        var tint = new Color("e5ffed");
        if (game.InWorld && frame!.Raining == true)
        {
            tint = new Color("acd4ed");
        }
        if (!game.InWorld && !entry.IsYard)
        {
            tint = new Color("534374");
        }
        for (float x = Mathf.PosMod(camera.X, patch) - patch; x < Size.X; x += patch)
        {
            for (float y = Mathf.PosMod(camera.Y, patch) - patch; y < Size.Y; y += patch)
            {
                DrawTextureRect(meadow, new Rect2(x, y, patch, patch), false, tint);
            }
        }

        if (entry.FarmPoint is { } farm && entry.GatePoint is { } gate)
        {
            var start = CellAt(farm);
            var end = CellAt(gate);
            Vector2[] path = [start, new(start.X, camera.Y), new(end.X, camera.Y), end];
            DrawPolyline(path, new Color("bc954e"), 55);
            DrawPolyline(path, new Color("f1cf87"), 47);
        }

        if (frame!.DockBoard is { } board)
        {
            foreach (var deck in board.Deck)
            {
                DrawRect(new Rect2(CellAt(deck) - Vector2.One * 34, Vector2.One * 68), new Color("a86b37"));
            }
            var point = CellAt(board.X, board.Y);
            DrawRect(new Rect2(point.X - 4, point.Y - 28, 8, 42), new Color("85532b"));
            DrawRect(new Rect2(point.X - 33, point.Y - 43, 66, 32), new Color("b87a3b"));
            Caption(point + new Vector2(0, -22), "码头");
        }

        foreach (var obstacle in entry.BlockedCells)
        {
            Stamp(Icon.Ore, CellAt(obstacle), Cell);
        }
    }

    private void DrawYard()
    {
        var entry = game.Entry;
        if (entry.YardExtent is { } extent)
        {
            var size = new Vector2(2 * extent.X + 1, 2 * extent.Y + 1) * Cell;
            var border = new Rect2(camera - size / 2, size);
            DrawRect(border, new Color("785036"), false, 10);
            DrawRect(border, new Color("ebb76d"), false, 5);
            for (int x = -extent.X; x <= extent.X; x += 2)
            {
                Stamp(Icon.Tree, CellAt(x, extent.Y + 1), 139);
                Stamp(Icon.Tree, CellAt(x, -extent.Y - 2), 148);
            }
        }

        for (int index = 0; index < entry.YardPlots.Count; index++)
        {
            var plot = game.Farm?.Plots.FirstOrDefault(p => p.Number == index + 1);
            var center = CellAt(entry.YardPlots[index]);
            DrawSoil(center, plot?.Watered == true, plot?.Crop.Length > 0, plot?.Ready == true);
            var cell = entry.YardPlots[index];
            if (game.DistanceSquared(cell.X, cell.Y) > 0)
            {
                Caption(center + new Vector2(0, 26), $"{index + 1} 号田");
            }
        }
        if (game.Yard is { } yard)
        {
            foreach (var tile in yard.Tiles)
            {
                var center = CellAt(tile.X, tile.Y);
                switch (tile.Ground)
                {
                    case Ground.Soil:
                        var crop = yard.Crops.FirstOrDefault(c => c.Crop == tile.Crop);
                        DrawSoil(center, tile.Watered, tile.Crop.Length > 0, tile.Growth >= crop?.Days);
                        break;
                    case Ground.Path:
                        DrawRect(new Rect2(center - Vector2.One * 35, Vector2.One * 70), new Color("ddb578"));
                        break;
                    case Ground.Jar:
                        Stamp(Icon.Jar, center, 54);
                        break;
                    case Ground.Tower:
                        Stamp(Icon.Tower, center, 76);
                        break;
                }
            }
        }
        var cursor = CellAt(Target.X, Target.Y);
        DrawRect(new Rect2(cursor - Vector2.One * 33, Vector2.One * 66), new Color("fff4a2"), false, 4);
    }

    private void DrawSoil(Vector2 point, bool wet, bool planted, bool ready)
    {
        var box = new Rect2(point - Vector2.One * 33, Vector2.One * 66);
        DrawRect(box, new Color("75402d"));
        DrawRect(box.Grow(-4), new Color(wet ? "905032" : "c77d47"));
        for (int i = -1; i <= 1; i++)
        {
            DrawLine(point + new Vector2(-22, i * 15), point + new Vector2(22, i * 15), new Color("66382872"), 4);
        }
        if (planted)
        {
            Stamp(ready ? Icon.Radish : Icon.Sprout, point, 57);
        }
    }
}
