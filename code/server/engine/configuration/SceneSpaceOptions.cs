using System.IO;

namespace TGame;

public sealed class SceneSpaceOptions
{
    public int VisibleRadius { get; init; } = 12;

    public int HistoryCapacity { get; init; } = 128;

    internal void Validate()
    {
        if (HistoryCapacity <= 0)
        {
            throw new InvalidDataException("sceneSpace.historyCapacity must be positive.");
        }

        if (VisibleRadius <= 0)
        {
            throw new InvalidDataException("sceneSpace.visibleRadius must be positive.");
        }
    }
}
