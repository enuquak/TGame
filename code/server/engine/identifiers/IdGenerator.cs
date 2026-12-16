using System.Globalization;

namespace TGame.Server.Engine;

public sealed class IdGenerator : IDisposable
{
    private const int SequenceWaitMilliseconds = 1;

    private readonly Lock sync = new();
    private readonly TimeProvider clock;
    private readonly SnowflakeSequence sequence;
    private bool disposed;

    public IdGenerator(ServerProcess process)
        : this(process, TimeProvider.System)
    {
    }

    internal IdGenerator(ServerProcess process, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(process);
        this.clock = clock;
        sequence = new SnowflakeSequence(process);
    }

    public string GenId()
    {
        while (true)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);

                long timestamp = clock.GetUtcNow().ToUnixTimeMilliseconds();
                var id = sequence.TryGenId(timestamp);
                if (id.HasValue)
                {
                    return id.Value.ToString(CultureInfo.InvariantCulture);
                }
            }

            // 同一毫秒的序号已耗尽，在锁外等待下一毫秒。
            Thread.Sleep(SequenceWaitMilliseconds);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
        }
    }
}
