using System.IO;

namespace TGame;

public sealed class SceneSpaceOptions
{
    public int VisibleRadius { get; init; } = 12;

    public int HistoryCapacity { get; init; } = 128;

    public int HalfExtent { get; init; } = 100;
    public int StepSize { get; init; } = 1;
    public int MoveIntervalMilliseconds { get; init; } = 100;

    internal void Validate()
    {
        if (StepSize <= 0 ||
            HalfExtent < StepSize ||
            StepSize > VisibleRadius ||
            MoveIntervalMilliseconds <= 0)
        {
            throw new InvalidDataException("sceneSpace requires a positive movement interval and a step within the map and visible radius.");
        }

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
