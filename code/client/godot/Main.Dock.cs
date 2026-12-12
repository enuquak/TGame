using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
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
            var stock = bag.Inventory.Items.FirstOrDefault(row => row.ItemId == material.ItemId)?.Quantity ?? 0;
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
