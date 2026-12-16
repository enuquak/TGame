namespace TGame.Server.Engine;

internal sealed class SnowflakeSequence
{
    private const int SequenceBits = 16;
    private const int TimestampShift = sizeof(uint) * 8 + SequenceBits;

    private readonly UInt128 processComponent;
    private long lastTimestamp = -1;
    private ushort sequence;

    internal SnowflakeSequence(ServerProcess process)
    {
        processComponent = (UInt128)process.ProcessId << SequenceBits;
    }

    internal UInt128? TryGenId(long timestamp)
    {
        if (timestamp < 0)
        {
            throw new InvalidOperationException("The clock is before the Unix epoch.");
        }

        if (timestamp < lastTimestamp)
        {
            throw new InvalidOperationException("The clock moved backwards; ID generation is suspended until it catches up.");
        }

        if (timestamp == lastTimestamp)
        {
            if (sequence == ushort.MaxValue)
            {
                return null;
            }

            sequence++;
        }
        else
        {
            lastTimestamp = timestamp;
            sequence = 0;
        }

        // 从高到低依次为预留 16 位、Unix 毫秒 64 位、进程身份 32 位、序号 16 位。
        return ((UInt128)timestamp << TimestampShift) | processComponent | sequence;
    }
}
