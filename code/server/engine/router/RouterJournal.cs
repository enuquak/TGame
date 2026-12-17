using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Google.Protobuf;
using TGame.Transport;

namespace TGame.Server.Engine;

// ownership.bin 是最近一次发布的快照。ownership.N.wal 的第一条提交应为 N + 1。
internal sealed class RouterJournal : IDisposable
{
    private const int MaximumFrameBytes = 1024 * 1024;
    private const int HeaderBytes = 16;
    private const int LengthBytes = 8;
    private readonly string directory;
    private readonly string snapshotPath;
    private readonly FileStream directoryLock;
    private FileStream? activeLog;
    private long? unconfirmedFrameStart;

    internal RouterJournal(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        snapshotPath = Path.Combine(this.directory, "ownership.bin");
        directoryLock = new FileStream(snapshotPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal long LastSegmentBoundary { get; private set; }

    internal long RestoreInto(RouterOwnershipTable targetTable)
    {
        var segmentStarts = ReadSegmentStarts();
        if (!File.Exists(snapshotPath))
        {
            if (segmentStarts.Length != 0)
            {
                throw new InvalidDataException("Missing Router snapshot for existing logs.");
            }

            WriteSnapshot(0, 0, []);
        }

        var lastOperationId = ReplaySnapshotAndLogs(segmentStarts, targetTable, includeActiveLog: true);
        if (segmentStarts.Length == 0)
        {
            activeLog = OpenSegment(lastOperationId, FileMode.CreateNew);
        }
        else
        {
            activeLog = OpenSegment(segmentStarts[^1], FileMode.Open);
        }

        activeLog.Seek(0, SeekOrigin.End);
        return lastOperationId;
    }

    // 刷盘失败时帧可能只写了一部分，也可能已完整写入。下一次应答前先退到最后一次确认的位置。
    internal void DiscardFailedAppend()
    {
        if (unconfirmedFrameStart is not { } frameStart)
        {
            return;
        }

        var log = activeLog!;
        log.SetLength(frameStart);
        log.Position = frameStart;
        log.Flush(flushToDisk: true);
        unconfirmedFrameStart = null;
    }

    internal void AppendAndFlush(RouterJournalEntry entry)
    {
        var log = activeLog!;
        var data = entry.ToByteArray();
        unconfirmedFrameStart = log.Position;
        WriteFrame(log, data);
        log.Flush(flushToDisk: true);
        unconfirmedFrameStart = null;
    }

    // 调用者持有归属表锁。已确认的提交都已刷盘，只需关闭原日志并切换写入目标。
    internal void StartNextLogSegment(long lastOperationId)
    {
        // 新段创建失败时，旧段仍可安全追加。
        var sealedLog = activeLog!;
        activeLog = OpenSegment(lastOperationId, FileMode.CreateNew);
        LastSegmentBoundary = lastOperationId;
        sealedLog.Dispose();
    }

    // 同时只允许一次合并。最后一个日志段仍在写入，后台只读取它的文件名。
    internal List<KeyValuePair<string, RouterEntityRegistration>> MergeSealedSegments(long snapshotOperationId,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var segmentStarts = ReadSegmentStarts();
        if (segmentStarts.Length == 0 || segmentStarts[^1] != snapshotOperationId)
        {
            throw new InvalidDataException("Missing active Router log at checkpoint.");
        }

        var snapshotTable = new RouterOwnershipTable();
        ReplaySnapshotAndLogs(segmentStarts, snapshotTable, includeActiveLog: false);
        var expiredRegistrations = snapshotTable.ExcludeExpiredOwners(processes);
        WriteSnapshot(snapshotOperationId, snapshotTable.Count, snapshotTable.CreateSnapshotEntries(snapshotOperationId));

        // 先发布完整的新快照。若在删除旧段期间退出，下次恢复按快照位置跳过已合并的段。
        foreach (var start in segmentStarts)
        {
            if (start < snapshotOperationId)
            {
                File.Delete(SegmentPath(start));
            }
        }

        return expiredRegistrations;
    }

    private long ReplaySnapshotAndLogs(long[] segmentStarts, RouterOwnershipTable targetTable, bool includeActiveLog)
    {
        // 旧版文件可能在快照末尾追加了提交。首次切段前允许修复其中未写完的尾帧。
        var allowSnapshotTailRepair = segmentStarts.Length == 0;
        var lastOperationId = ReadSnapshot(targetTable, allowSnapshotTailRepair);
        if (includeActiveLog)
        {
            LastSegmentBoundary = lastOperationId;
        }

        if (segmentStarts.Length > 0 && segmentStarts[^1] < lastOperationId)
        {
            throw new InvalidDataException("Router snapshot is ahead of all log segments.");
        }

        for (int i = 0; i < segmentStarts.Length; i++)
        {
            var start = segmentStarts[i];
            if (start < lastOperationId)
            {
                // 只有快照已覆盖的段可以忽略。已读段的末尾会在下方严格核对。
                continue;
            }

            if (start != lastOperationId)
            {
                throw new InvalidDataException("Missing Router log segment.");
            }

            var isActiveSegment = i == segmentStarts.Length - 1;
            if (isActiveSegment && !includeActiveLog)
            {
                break;
            }

            using var input = OpenInput(SegmentPath(start), isActiveSegment);
            lastOperationId = ReadRecords(input, lastOperationId, 0, isActiveSegment, targetTable);
            if (!isActiveSegment && lastOperationId != segmentStarts[i + 1])
            {
                throw new InvalidDataException("Router log does not reach the next segment boundary.");
            }
        }

        return lastOperationId;
    }

    private long ReadSnapshot(RouterOwnershipTable targetTable, bool allowSnapshotTailRepair)
    {
        using var input = OpenInput(snapshotPath, allowSnapshotTailRepair);
        var header = ReadFrame(input);
        if (header is null || header.Length != HeaderBytes)
        {
            throw new InvalidDataException("Incomplete Router snapshot header.");
        }

        if (!header.AsSpan(0, 4).SequenceEqual("TGR1"u8))
        {
            throw new InvalidDataException("Invalid Router snapshot header.");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        var lastOperationId = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        if (count < 0 || lastOperationId < 0)
        {
            throw new InvalidDataException("Negative Router snapshot count or position.");
        }

        if (count > 0 && lastOperationId == 0)
        {
            throw new InvalidDataException("Invalid Router snapshot position.");
        }

        return ReadRecords(input, lastOperationId, count, allowSnapshotTailRepair, targetTable);
    }

    private static long ReadRecords(FileStream input, long operationId, int remainingSnapshotEntities,
        bool repairTail, RouterOwnershipTable targetTable)
    {
        while (input.Position < input.Length)
        {
            var frameStart = input.Position;
            var data = ReadFrame(input);
            if (data is null)
            {
                if (remainingSnapshotEntities > 0 || !repairTail)
                {
                    throw new InvalidDataException("Incomplete Router snapshot or sealed log.");
                }

                // 最后一次追加未写完，丢弃残帧后才能继续追加。完整帧校验失败不在此处理。
                input.SetLength(frameStart);
                input.Position = frameStart;
                input.Flush(flushToDisk: true);
                break;
            }

            var entry = RouterJournalEntry.Parser.ParseFrom(data);
            var isSnapshotEntry = remainingSnapshotEntities > 0;
            if (!isSnapshotEntry)
            {
                operationId = checked(operationId + 1);
            }

            if (entry.OperationId != operationId ||
                entry.ZkNodeCreationId <= 0 ||
                entry.Batch is null ||
                !ServerProcess.TryParse(entry.Process, out var owner))
            {
                throw new InvalidDataException("Invalid or discontinuous Router log.");
            }

            if (isSnapshotEntry)
            {
                remainingSnapshotEntities -= entry.Batch.Changes.Count;
                if (remainingSnapshotEntities < 0)
                {
                    throw new InvalidDataException("Router snapshot count mismatch.");
                }
            }

            var host = new PeerIdentity(owner, entry.ZkNodeCreationId);
            targetTable.ReplayEntry(host, entry.Batch, isSnapshotEntry);
        }

        if (remainingSnapshotEntities != 0)
        {
            throw new InvalidDataException("Incomplete Router snapshot.");
        }

        return operationId;
    }

    private void WriteSnapshot(long operationId, int count, IEnumerable<RouterJournalEntry> records)
    {
        var temp = snapshotPath + ".tmp";
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Span<byte> header = stackalloc byte[HeaderBytes];
            "TGR1"u8.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], count);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], operationId);
            WriteFrame(output, header);
            foreach (var record in records)
            {
                WriteFrame(output, record.ToByteArray());
                count -= record.Batch.Changes.Count;
            }

            if (count != 0)
            {
                throw new InvalidDataException("Router snapshot count mismatch.");
            }

            output.Flush(flushToDisk: true);
        }

        File.Move(temp, snapshotPath, overwrite: true);
    }

    private string SegmentPath(long start)
    {
        var operationId = start.ToString(CultureInfo.InvariantCulture);
        return Path.Combine(directory, $"ownership.{operationId}.wal");
    }

    private long[] ReadSegmentStarts()
    {
        var segmentStarts = new List<long>();
        foreach (var segment in Directory.EnumerateFiles(directory, "ownership.*.wal"))
        {
            var text = Path.GetExtension(Path.GetFileNameWithoutExtension(segment));
            if (text.Length < 2 ||
                !long.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                SegmentPath(start) != segment)
            {
                throw new InvalidDataException($"Invalid Router log name: {segment}.");
            }

            segmentStarts.Add(start);
        }

        segmentStarts.Sort();
        return segmentStarts.ToArray();
    }

    private FileStream OpenSegment(long start, FileMode mode) =>
        new(SegmentPath(start), mode, FileAccess.Write, FileShare.Read);

    private static FileStream OpenInput(string name, bool repairTail) =>
        new(name, FileMode.Open, repairTail ? FileAccess.ReadWrite : FileAccess.Read, FileShare.Read);

    private static void WriteFrame(Stream stream, ReadOnlySpan<byte> data)
    {
        if (data.Length > MaximumFrameBytes)
        {
            throw new InvalidDataException("Router record too large.");
        }

        Span<byte> prefix = stackalloc byte[LengthBytes];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], ~data.Length);
        stream.Write(prefix);
        stream.Write(data);
        stream.Write(SHA256.HashData(data));
    }

    private static byte[]? ReadFrame(FileStream stream)
    {
        if (stream.Length - stream.Position < LengthBytes)
        {
            return null;
        }

        Span<byte> prefix = stackalloc byte[LengthBytes];
        stream.ReadExactly(prefix);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        var invertedLength = BinaryPrimitives.ReadInt32LittleEndian(prefix[4..]);
        if (length is <= 0 or > MaximumFrameBytes || ~length != invertedLength)
        {
            throw new InvalidDataException("Invalid Router frame size.");
        }

        if (stream.Length - stream.Position < length + SHA256.HashSizeInBytes)
        {
            return null;
        }

        var data = new byte[length];
        Span<byte> checksum = stackalloc byte[SHA256.HashSizeInBytes];
        stream.ReadExactly(data);
        stream.ReadExactly(checksum);
        if (!checksum.SequenceEqual(SHA256.HashData(data)))
        {
            throw new InvalidDataException("Invalid Router record checksum.");
        }

        return data;
    }

    public void Dispose()
    {
        try
        {
            activeLog?.Dispose();
        }
        finally
        {
            directoryLock.Dispose();
        }
    }
}
