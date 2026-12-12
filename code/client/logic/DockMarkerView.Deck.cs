using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed partial record DockMarkerView
{
    public IReadOnlyList<Admission.MapPoint> Deck { get; init; } = [];

    private static IReadOnlyList<Admission.MapPoint> ReadDeck(JsonNode? node)
    {
        if (node is null)
        {
            return [];
        }
        return node.AsArray().Select(cell => new Admission.MapPoint(
            cell?["x"]?.GetValue<int>() ?? throw Wire.Missing("deck.x"),
            cell?["y"]?.GetValue<int>() ?? throw Wire.Missing("deck.y"))).ToArray();
    }
}
