using TGame.Server.Engine;

internal static class MpscRingChecks
{
    public static async Task RunAsync(TimeSpan timeout)
    {
        await Task.Run(() => CheckCloseAsync(timeout)).WaitAsync(timeout);
        await Task.Run(CheckWraparound).WaitAsync(timeout);
        await Task.Run(CheckCounterRollover).WaitAsync(timeout);
        await Task.Run(CheckProducersAsync).WaitAsync(timeout);
    }

    private static async Task CheckCloseAsync(TimeSpan timeout)
    {
        var ring = new MpscRing<string>(3);
        var a = Reserve(ring);
        var b = Reserve(ring);
        ring.Publish(b, "B");
        if (!ring.TryGetWritePosition(out var beforeClose))
        {
            throw new Exception("The third slot should still be available.");
        }

        ring.Close();
        ring.Close();
        if (ring.TryReserve(ref beforeClose) || ring.TryGetWritePosition(out _))
        {
            throw new Exception("Close must reject both stale and new writers.");
        }

        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() =>
        {
            entered.SetResult(Thread.CurrentThread);
            return ring.Take();
        });
        try
        {
            var reader = await entered.Task.WaitAsync(timeout);
            bool WaitingForHead() => (reader.ThreadState & ThreadState.WaitSleepJoin) != 0;
            if (!SpinWait.SpinUntil(() => first.IsCompleted || WaitingForHead(), timeout) || first.IsCompleted)
            {
                throw new Exception("Take must wait for A even after B is published and the ring is closed.");
            }
        }
        finally
        {
            ring.Publish(a, "A");
        }

        if (await first != "A" || ring.Take() != "B" || ring.Take() is not null)
        {
            throw new Exception("A closed ring must drain A then B before returning null.");
        }
    }

    private static void CheckWraparound()
    {
        const int capacity = 3;
        var ring = new MpscRing<string>(capacity);
        for (var round = 0; round < 4; round++)
        {
            for (var slot = 0; slot < capacity; slot++)
            {
                ring.Publish(Reserve(ring), $"{round}/{slot}");
            }

            if (ring.TryGetWritePosition(out var extra) && ring.TryReserve(ref extra))
            {
                throw new Exception("A full ring accepted another reservation.");
            }

            for (var slot = 0; slot < capacity; slot++)
            {
                if (ring.Take() != $"{round}/{slot}")
                {
                    throw new Exception($"Unexpected item after wraparound at round {round}, slot {slot}.");
                }
            }
        }

        ring.Close();
        if (ring.Take() is not null)
        {
            throw new Exception("The closed ring should be empty after the last round.");
        }
    }

    private static async Task CheckProducersAsync()
    {
        var ring = new MpscRing<string>(2);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<long> ProduceAsync(string item)
        {
            if (!ring.TryGetWritePosition(out var position))
            {
                throw new Exception("Both producers should observe the open ring.");
            }

            // 两者都读到同一写位置后再放行，后占位的一方必须在 TryReserve 内重试。
            await start.Task;
            if (!ring.TryReserve(ref position))
            {
                throw new Exception("A competing producer failed to reserve the remaining slot.");
            }

            ring.Publish(position, item);
            return position.Sequence;
        }

        var left = ProduceAsync("left");
        var right = ProduceAsync("right");
        start.SetResult();
        var positions = await Task.WhenAll(left, right);
        ring.Close();

        if (positions[0] == positions[1])
        {
            throw new Exception("The producers reserved the same position.");
        }

        var leftFirst = positions[0] < positions[1];
        var first = leftFirst ? "left" : "right";
        var second = leftFirst ? "right" : "left";
        if (ring.Take() != first || ring.Take() != second || ring.Take() is not null)
        {
            throw new Exception("Each producer's item must be consumed exactly once in reservation order.");
        }
    }

    private static void CheckCounterRollover()
    {
        var ring = new MpscRing<string>(1);
        if (!ring.TryGetWritePosition(out var initial))
        {
            throw new Exception("The initial position must be available.");
        }

        // 旧周期在写序号 1 且未满时留下快照。快进到旧周期已排空，两端即将从 0 开始。
        var stale = initial with { Sequence = 1 };
        Volatile.Write(ref initial.Epoch.State, long.MaxValue);
        ring.Publish(Reserve(ring), "new cycle");
        // 现在写序号再次是 1，但唯一的槽位已满；只对比数字的 CAS 会错误成功。
        if (ring.TryReserve(ref stale))
        {
            throw new Exception("An old observation overwrote a full slot in the next counter cycle.");
        }

        ring.Close();
        if (ring.Take() != "new cycle" || ring.Take() is not null)
        {
            throw new Exception("Work in the new counter cycle must drain normally.");
        }
    }

    private static MpscRing<string>.WritePosition Reserve(MpscRing<string> ring)
    {
        if (!ring.TryGetWritePosition(out var position) || !ring.TryReserve(ref position))
        {
            throw new Exception("Expected an available slot in the open ring.");
        }

        return position;
    }
}
