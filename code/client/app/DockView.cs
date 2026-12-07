using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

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

internal sealed record DockMaterialView(string ItemId, string Name, int Required, int Delivered);
internal sealed record DockBoardView(string BaseId, string SceneId, string Version, string Stage,
    long Revision, DockMaterialView[] Materials, string RequestId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(DockBoardView))]
internal partial class DockJson : JsonSerializerContext;
