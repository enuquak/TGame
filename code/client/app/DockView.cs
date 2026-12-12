using System.Text.Json.Serialization;

namespace TGame.Client;

internal sealed record DockMaterialView(string ItemId, string Name, int Required, int Delivered);
internal sealed record DockBoardView(string BaseId, string SceneId, string Version, string Stage,
    long Revision, DockMaterialView[] Materials, string RequestId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(DockBoardView))]
internal partial class DockJson : JsonSerializerContext;
