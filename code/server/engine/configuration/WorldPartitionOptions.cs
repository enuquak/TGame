using System.IO;

namespace TGame;

public sealed class WorldPartitionOptions
{
    public required int CellSize { get; init; }
    public required int SampleMilliseconds { get; init; }
    public required int SplitResidents { get; init; }
    public required int MergeResidents { get; init; } = -1;
    public required int HotSamples { get; init; }
    public required int ColdSamples { get; init; }
    public required int CooldownSamples { get; init; } = -1;
    public required int MaxBlocks { get; init; }

    internal void Validate()
    {
        if (CellSize <= 0 || SampleMilliseconds <= 0 || MaxBlocks < 1)
        {
            throw new InvalidDataException("Invalid world partition grid, sampling interval or capacity.");
        }
        if (MergeResidents < 0 || SplitResidents <= MergeResidents || SplitResidents < 2)
        {
            throw new InvalidDataException("World split threshold must exceed the merge threshold and allow two occupied blocks.");
        }
        if (HotSamples < 1 || ColdSamples < 1 || CooldownSamples < 0)
        {
            throw new InvalidDataException("Invalid world partition hysteresis windows.");
        }
    }
}
