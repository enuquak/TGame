namespace TGame.Server.Engine;

/// <summary>有界多生产者、单消费者队列。写序号的符号位表示入口已关闭。</summary>
internal sealed class MpscRing<T> where T : class
{
    private const long Closed = long.MinValue;

    private readonly T?[] slots;
    private readonly long sequenceLimit;
    private WriteEpoch writer = new();
    private long readPosition;
    private TaskCompletionSource? readerWakeup;

    internal MpscRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        slots = new T?[capacity];
        // 在容量的整数倍处回绕，非 2 的幂容量也能连续复用槽位。
        sequenceLimit = long.MaxValue / capacity * capacity;
    }

    internal bool TryGetWritePosition(out WritePosition position)
    {
        while (true)
        {
            var epoch = CurrentEpoch(out var write);
            position = new WritePosition(epoch, write);
            if (write < 0)
            {
                return false;
            }

            var pending = write - Volatile.Read(ref readPosition);
            if (pending < 0)
            {
                pending += sequenceLimit;
            }

            if (pending < slots.Length)
            {
                return true;
            }

            // 两次采样间可能已有其他生产者和消费者推进，重新确认后才报告队满。
            if (write == Volatile.Read(ref epoch.State))
            {
                return false;
            }
        }
    }

    // position 来自 TryGetWritePosition；竞争失败时必须重新检查容量及关闭位。
    internal bool TryReserve(ref WritePosition position)
    {
        do
        {
            var sequence = position.Sequence;
            if (Interlocked.CompareExchange(ref position.Epoch.State, sequence + 1, sequence) == sequence)
            {
                return true;
            }
        }
        while (TryGetWritePosition(out position));

        return false;
    }

    internal void Publish(WritePosition position, T item)
    {
        // 发布槽位和登记等待者用全栅栏配对，避免双方同时错过对方的写入。
        Interlocked.Exchange(ref slots[position.Sequence % slots.Length], item);
        Volatile.Read(ref readerWakeup)?.TrySetResult();
    }

    internal void Close()
    {
        while (true)
        {
            var epoch = CurrentEpoch(out var write);
            if (write < 0 || Interlocked.CompareExchange(ref epoch.State, Closed | write, write) == write)
            {
                break;
            }
        }

        Volatile.Read(ref readerWakeup)?.TrySetResult();
    }

    // 仅由逻辑线程调用。关门后仍要等到最后一个已占位的工作发布。
    internal T? Take()
    {
        var position = readPosition;
        var offset = (int)(position % slots.Length);
        while (true)
        {
            var item = Volatile.Read(ref slots[offset]);
            if (item is not null)
            {
                slots[offset] = null;
                var next = position + 1;
                Volatile.Write(ref readPosition, next == sequenceLimit ? 0 : next);
                return item;
            }

            if (IsClosedAt(position))
            {
                return null;
            }

            // 先登记，再复查队首和关门位置。信号属于本次等待，迟到的唤醒也安全。
            var wakeup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref readerWakeup, wakeup);
            if (Volatile.Read(ref slots[offset]) is null && !IsClosedAt(position))
            {
                wakeup.Task.GetAwaiter().GetResult();
            }

            Volatile.Write(ref readerWakeup, null);
        }
    }

    private bool IsClosedAt(long position)
    {
        var epoch = Volatile.Read(ref writer);
        return Volatile.Read(ref epoch.State) == (Closed | position);
    }

    private WriteEpoch CurrentEpoch(out long write)
    {
        while (true)
        {
            var epoch = Volatile.Read(ref writer);
            write = Volatile.Read(ref epoch.State);
            if (write != sequenceLimit)
            {
                return epoch;
            }

            // 旧计数永久停在上限。即使生产者暂停了整整一个计数周期，旧 CAS 也不能成功。
            Interlocked.CompareExchange(ref writer, new WriteEpoch(), epoch);
        }
    }

    internal sealed class WriteEpoch
    {
        internal long State;
    }

    internal readonly record struct WritePosition(WriteEpoch Epoch, long Sequence);
}
