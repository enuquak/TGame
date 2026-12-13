namespace TGame.Server.Engine;

/// <summary>有界多生产者、单消费者队列。写序号的符号位表示入口已关闭。</summary>
internal sealed class MpscRing<T> where T : class
{
    private const long Closed = long.MinValue;

    private readonly T?[] slots;
    private long writePosition;
    private long readPosition;
    private TaskCompletionSource? readerWakeup;

    internal MpscRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        slots = new T?[capacity];
    }

    internal bool TryGetWritePosition(out long position)
    {
        position = Volatile.Read(ref writePosition);
        return position >= 0 && position - Volatile.Read(ref readPosition) < slots.Length;
    }

    // position 来自 TryGetWritePosition；竞争失败时必须重新检查容量及关闭位。
    internal bool TryReserve(ref long position)
    {
        do
        {
            // 序号耗尽时在占位前失败，避免溢出占用关闭位。
            long next = checked(position + 1);
            if (Interlocked.CompareExchange(ref writePosition, next, position) == position)
            {
                return true;
            }
        }
        while (TryGetWritePosition(out position));

        return false;
    }

    internal void Publish(long position, T item)
    {
        // 发布槽位和登记等待者用全栅栏配对，避免双方同时错过对方的写入。
        Interlocked.Exchange(ref slots[position % slots.Length], item);
        WakeReader();
    }

    internal void Close()
    {
        Interlocked.Or(ref writePosition, Closed);
        WakeReader();
    }

    internal void WakeReader() => Volatile.Read(ref readerWakeup)?.TrySetResult();

    // 以下读取操作只有一个消费者。占位但尚未发布的队首既不可读，也不算排空。
    internal bool IsDrained => IsClosedAt(readPosition);

    internal T? TryTake()
    {
        var position = readPosition;
        var offset = (int)(position % slots.Length);
        var item = Volatile.Read(ref slots[offset]);
        if (item is not null)
        {
            slots[offset] = null;
            Volatile.Write(ref readPosition, position + 1);
        }

        return item;
    }

    internal void WaitForWork(Func<bool> shouldWake)
    {
        // 先登记，再复查队首、续体与停机条件，避免在两次检查之间错过唤醒。
        var wakeup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref readerWakeup, wakeup);
        if (Volatile.Read(ref slots[readPosition % slots.Length]) is null && !shouldWake())
        {
            wakeup.Task.GetAwaiter().GetResult();
        }

        Volatile.Write(ref readerWakeup, null);
    }

    internal T? Take()
    {
        while (true)
        {
            var item = TryTake();
            if (item is not null || IsDrained)
            {
                return item;
            }

            WaitForWork(() => IsDrained);
        }
    }

    private bool IsClosedAt(long position) => Volatile.Read(ref writePosition) == (Closed | position);
}
