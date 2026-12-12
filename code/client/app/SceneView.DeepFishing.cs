namespace TGame.Client;

public partial class SceneView
{
    private string? DeepFishingRestriction(SceneEntity target)
    {
        if (target.DeepFishing == null)
        {
            return null;
        }
        if (snapshot?.DockBoard is not { Stage: "open", Deck.Count: > 0 } board)
        {
            return "修好码头、开放栈桥后可钓深水鱼。";
        }
        var end = board.Deck[^1];
        if (snapshot.Self.X != end.X || snapshot.Self.Y != end.Y)
        {
            return $"请站到栈桥尽头 ({end.X}, {end.Y})。";
        }
        return snapshot.Raining.HasValue ? null : "等待河湾天气确认。";
    }
}
