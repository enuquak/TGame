using System.IO;

namespace TGame;

public sealed class SceneSpaceOptions
{
    public int VisibleRadius { get; init; } = 12;

    internal void Validate()
    {
        if (VisibleRadius <= 0)
        {
            throw new InvalidDataException("sceneSpace.visibleRadius must be positive.");
        }
    }
}
