using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Guidebook() => Run(async () =>
    {
        var bag = await game.InventoryAsync();
        var view = game.View;
        OpenSheet("河湾地图与钓讯");
        Line("走近后按 E 或直接点击目标。");
        if (game.Entry.FarmPoint is { } farm)
        {
            Line($"农舍    ({farm.X}, {farm.Y})");
        }
        if (game.Entry.GatePoint is { } gate)
        {
            Line($"矿洞    ({gate.X}, {gate.Y})");
        }
        if (view.DockBoard is { } dock)
        {
            Line($"码头收集板    ({dock.X}, {dock.Y})");
            if (DeepFishingHint() is { } hint)
            {
                Line(hint);
            }
        }
        foreach (var actor in view.Entities.Where(row => row.Kind != ActorKind.Player))
        {
            Line($"{actor.Name}    ({actor.X}, {actor.Y})");
            if (actor.DeepFishing?.OfferedItem(view.Raining) is { } offered)
            {
                Line($"{Weather(view.Raining == true)}天可钓    {bag.ItemName(offered)}");
            }
            if (view.Fishing is { CanReel: true, DeepWaterItem.Length: > 0 } line && actor.Id == line.TargetId)
            {
                Line($"本竿锁定    {bag.ItemName(line.DeepWaterItem)}");
            }
        }
        Choice("返回手册", Handbook);
    });

    private void Dock(string item = "", int quantity = 0) => Run(async () =>
    {
        var board = await game.DockAsync(item, quantity);
        var bag = await game.InventoryAsync();
        ShowDock(board, bag);
    });

    private void ShowDock(DockResult board, PlayerInventoryView bag)
    {
        OpenSheet("码头收集板");
        Line(board.Stage switch
        {
            DockStage.Ruined => "筹备木料与工人补给",
            DockStage.Frame => "木料已齐，等待工人补给",
            _ => "码头已修好，可以去栈桥尽头钓鱼了。"
        });
        foreach (var material in board.Materials)
        {
            var stock = bag.Stock(material.ItemId);
            Line($"{material.Name}    {material.Delivered}/{material.Required}    ·    背包 {stock}");
            int remaining = material.Required - material.Delivered;
            if (remaining > 0 && stock > 0)
            {
                Choice("交 1 份", () => Dock(material.ItemId, 1));
                if (remaining > 1 && stock >= remaining)
                {
                    Choice($"交余下 {remaining} 份", () => Dock(material.ItemId, remaining));
                }
            }
        }
        if (game.View.DockBoard is { Deck.Count: > 0 } marker)
        {
            var end = marker.Deck[^1];
            Line($"栈桥尽头    ({end.X}, {end.Y})");
        }
        Choice("刷新收集板", () => Dock());
        Watch(2000, async () =>
        {
            if (game.View.DockBoard?.Revision > board.Revision)
            {
                var watch = refreshSheet;
                var next = await game.DockAsync();
                if (!busy && watch == refreshSheet)
                {
                    ShowDock(next, bag);
                }
            }
        });
    }

    private string? DeepFishingHint()
    {
        if (game.View.DockBoard is not { Stage: "open", Deck.Count: > 0 } board)
        {
            return "修好码头后才能钓深水鱼。";
        }
        var end = board.Deck[^1];
        if (game.View.Self.X != end.X || game.View.Self.Y != end.Y)
        {
            return $"请站到栈桥尽头 ({end.X}, {end.Y})。";
        }
        return game.View.Raining.HasValue ? null : "等待河湾天气确认。";
    }
}
