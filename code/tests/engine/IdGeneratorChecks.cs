using System.Collections.Concurrent;
using System.Globalization;
using TGame;
using TGame.Server.Engine;

internal static class IdGeneratorChecks
{
    internal static void Run()
    {
        CheckProcessLayout();
        var process = new ServerProcess(ProcessType.BaseSvr, 1_000_000);
        var clock = new ManualClock(1_800_000_000_000);
        using var idGenerator = new IdGenerator(process, clock);
        string first = idGenerator.GenId();
        var value = UInt128.Parse(first, CultureInfo.InvariantCulture);
        Check(value >> 48 == (UInt128)clock.Timestamp, "Generator must use Unix milliseconds.");
        clock.Timestamp--;
        Expect<InvalidOperationException>(() => idGenerator.GenId());
        clock.Timestamp++;
        Check(idGenerator.GenId() == (value + 1).ToString(CultureInfo.InvariantCulture), "Rollback reset the sequence.");

        using var concurrent = new IdGenerator(process);
        var generated = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Parallel.For(0, 50000, _ => Check(generated.TryAdd(concurrent.GenId(), 0), "Concurrent duplicate ID."));

        foreach (var invalid in new[] { "", "0", "01", "-1", "+1", " 1", "1 ", "1\0", "340282366920938463463374607431768211456", "body-1" })
        {
            Check(!IdText.IsValid(invalid), "noncanonical ID accepted: " + invalid);
        }

        Check(IdText.IsValid("9223372036854775808"), "ID was truncated to signed long.");
        Check(IdText.IsValid(UInt128.MaxValue.ToString(CultureInfo.InvariantCulture)), "UInt128 max rejected.");
        Check(IdText.IsValid(first), "generated ID rejected");
        Console.WriteLine("PASS 128-bit Snowflake, 65536 IDs/ms, rollback, 50000 concurrent IDs and decimal validation.");
    }

    private static void CheckProcessLayout()
    {
        const long timestamp = 1_800_000_000_000;
        var process = new ServerProcess(ProcessType.BaseSvr, 1_000_000);
        var sequence = new SnowflakeSequence(process);
        var first = sequence.TryGenId(timestamp)!.Value;
        Check((first >> 112) == 0, "Reserved bits must be zero.");
        Check((first >> 48) == (UInt128)timestamp, "Unix milliseconds must occupy bits 48..111.");
        Check((uint)(first >> 16) == process.ProcessId, "Process identity was truncated.");
        Check((ushort)first == 0, "First sequence must be zero.");

        for (int i = 1; i <= ushort.MaxValue; i++)
        {
            Check(sequence.TryGenId(timestamp) == first + (uint)i, "Sequence skipped or wrapped.");
        }

        Check(sequence.TryGenId(timestamp) is null, "Sequence exhaustion must wait for the next millisecond.");
        Check(sequence.TryGenId(timestamp + 1) == first + (UInt128.One << 48), "Next millisecond did not reset the sequence.");
        Expect<InvalidOperationException>(() => sequence.TryGenId(timestamp));
        Expect<InvalidOperationException>(() => new SnowflakeSequence(process).TryGenId(-1));

        var future = new SnowflakeSequence(process).TryGenId(long.MaxValue)!.Value;
        Check((future >> 48) == long.MaxValue, "Timestamp high bits were lost during the shift.");
        Check(new SnowflakeSequence(process with { Type = ProcessType.SceneSvr }).TryGenId(timestamp) != first,
            "Different process types collided.");
        Check(new SnowflakeSequence(process with { ChannelId = 1_000_001 }).TryGenId(timestamp) != first,
            "Different instances collided.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private sealed class ManualClock(long timestamp) : TimeProvider
    {
        internal long Timestamp = timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Timestamp);
    }
}
