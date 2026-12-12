using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed partial record DockMarkerView(int X, int Y, string Stage, long Revision)
{
    internal static DockMarkerView? Read(JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }
        return new DockMarkerView(value["x"]!.GetValue<int>(), value["y"]!.GetValue<int>(),
            Wire.Text(value, "stage").ToLowerInvariant(), value["revision"]!.GetValue<long>())
        {
            Deck = ReadDeck(value["deck"])
        };
    }
}
