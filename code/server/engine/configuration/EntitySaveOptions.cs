using System.IO;

namespace TGame.Server.Engine;

public sealed class EntitySaveOptions
{
    public int IntervalMilliseconds { get; init; }
    public int BatchSize { get; init; }
    public int MaxConcurrency { get; init; }

    public void Validate()
    {
        if (IntervalMilliseconds <= 0 || BatchSize <= 0 || MaxConcurrency <= 0)
        {
            throw new InvalidDataException("Entity save interval, batch size and concurrency must be positive.");
        }
    }
}
