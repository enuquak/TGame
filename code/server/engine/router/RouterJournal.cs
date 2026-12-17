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
    private readonly string path;
    private readonly FileStream lease;
    private FileStream? file;

    internal RouterJournal(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        path = Path.Combine(this.directory, "ownership.bin");
        lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal long LastCut { get; private set; }

    internal long Restore(Action<PeerIdentity, ReqBatchChangeRouterEntities, bool> apply)
    {
        var starts = SegmentStarts();
        if (!File.Exists(path))
        {
            if (starts.Length != 0)
            {
                throw new InvalidDataException("Missing Router snapshot for existing logs.");
            }

            WriteSnapshot(0, 0, []);
        }

        var position = Replay(starts, apply, recovering: true);
        var active = starts.Length == 0 ? position : starts[^1];
        file = OpenSegment(active, starts.Length == 0 ? FileMode.CreateNew : FileMode.Open);
        file.Seek(0, SeekOrigin.End);
        return position;
    }

    internal void Append(RouterJournalEntry commit)
    {
        WriteFrame(file!, commit.ToByteArray());
        file!.Flush(flushToDisk: true);
    }

    // 调用者持有归属表锁。已确认的提交都已刷盘，只需关闭原日志并切换写入目标。
    internal void Rotate(long position)
    {
        file!.Dispose();
        file = OpenSegment(position, FileMode.CreateNew);
        LastCut = position;
    }

    // 同时只允许一次合并。最后一个日志段仍在写入，后台只读取它的文件名。
    internal List<KeyValuePair<string, RouterEntityRegistration>> Compact(long through,
        IReadOnlyDictionary<ServerProcess, DiscoveredProcess> processes)
    {
        var starts = SegmentStarts();
        if (starts.Length == 0 || starts[^1] != through)
        {
            throw new InvalidDataException("Missing active Router log at checkpoint.");
        }

        var copy = new RouterOwnershipTable();
        Replay(starts, copy.Replay, recovering: false);
        var expired = copy.ExcludeExpiredOwners(processes);
        WriteSnapshot(through, copy.Count, copy.Snapshot(through));

        // 先发布完整的新快照。若在删除旧段期间退出，下次恢复按快照位置跳过已合并的段。
        foreach (var start in starts)
        {
            if (start < through)
            {
                File.Delete(SegmentPath(start));
            }
        }

        return expired;
    }

    private long Replay(long[] starts, Action<PeerIdentity, ReqBatchChangeRouterEntities, bool> apply, bool recovering)
    {
        // 旧版文件可能在快照末尾追加了提交。首次切段前允许修复其中未写完的尾帧。
        var legacy = starts.Length == 0;
        var position = ReadSnapshot(apply, legacy);
        if (recovering)
        {
            LastCut = position;
        }

        if (!legacy && starts[^1] < position)
        {
            throw new InvalidDataException("Router snapshot is ahead of all log segments.");
        }

        for (int i = 0; i < starts.Length; i++)
        {
            var start = starts[i];
            if (start < position)
            {
                // 只有快照已覆盖的段可以忽略。已读段的末尾会在下方严格核对。
                continue;
            }

            if (start != position)
            {
                throw new InvalidDataException("Missing Router log segment.");
            }

            var active = i == starts.Length - 1;
            if (active && !recovering)
            {
                break;
            }

            using var input = OpenInput(SegmentPath(start), active);
            position = ReadRecords(input, position, 0, active, apply);
            if (!active && position != starts[i + 1])
            {
                throw new InvalidDataException("Router log does not reach the next segment boundary.");
            }
        }

        return position;
    }

    private long ReadSnapshot(Action<PeerIdentity, ReqBatchChangeRouterEntities, bool> apply, bool legacy)
    {
        using var input = OpenInput(path, legacy);
        var header = ReadFrame(input);
        if (header is not { Length: HeaderBytes } || !header.AsSpan(0, 4).SequenceEqual("TGR1"u8))
        {
            throw new InvalidDataException("Invalid Router snapshot header.");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        var position = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        if (count < 0 || position < 0 || (count > 0 && position == 0))
        {
            throw new InvalidDataException("Invalid Router snapshot position.");
        }

        return ReadRecords(input, position, count, legacy, apply);
    }

    private static long ReadRecords(FileStream file, long operationId, int remaining, bool repairTail,
        Action<PeerIdentity, ReqBatchChangeRouterEntities, bool> apply)
    {
        while (file.Position < file.Length)
        {
            var position = file.Position;
            var data = ReadFrame(file);
            if (data is null)
            {
                if (remaining > 0 || !repairTail)
                {
                    throw new InvalidDataException("Incomplete Router snapshot or sealed log.");
                }

                // 最后一次追加未写完，丢弃残帧后才能继续追加。完整帧校验失败不在此处理。
                file.SetLength(position);
                file.Position = position;
                file.Flush(flushToDisk: true);
                break;
            }

            var commit = RouterJournalEntry.Parser.ParseFrom(data);
            var snapshot = remaining > 0;
            if (!snapshot)
            {
                operationId = checked(operationId + 1);
            }

            if (commit.OperationId != operationId ||
                commit.ZkNodeCreationId <= 0 ||
                commit.Batch is null ||
                !ServerProcess.TryParse(commit.Process, out var owner))
            {
                throw new InvalidDataException("Invalid or discontinuous Router log.");
            }

            if (snapshot)
            {
                remaining -= commit.Batch.Changes.Count;
                if (remaining < 0)
                {
                    throw new InvalidDataException("Router snapshot count mismatch.");
                }
            }

            apply(new PeerIdentity(owner, commit.ZkNodeCreationId), commit.Batch, snapshot);
        }

        if (remaining != 0)
        {
            throw new InvalidDataException("Incomplete Router snapshot.");
        }

        return operationId;
    }

    private void WriteSnapshot(long operationId, int count, IEnumerable<RouterJournalEntry> records)
    {
        var temp = path + ".tmp";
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

        File.Move(temp, path, overwrite: true);
    }

    private string SegmentPath(long start) => Path.Combine(directory, $"ownership.{start.ToString(CultureInfo.InvariantCulture)}.wal");

    private long[] SegmentStarts()
    {
        var starts = new List<long>();
        foreach (var segment in Directory.EnumerateFiles(directory, "ownership.*.wal"))
        {
            var text = Path.GetExtension(Path.GetFileNameWithoutExtension(segment));
            if (text.Length < 2 ||
                !long.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                SegmentPath(start) != segment)
            {
                throw new InvalidDataException($"Invalid Router log name: {segment}.");
            }

            starts.Add(start);
        }

        starts.Sort();
        return starts.ToArray();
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
        if (length is <= 0 or > MaximumFrameBytes || ~length != BinaryPrimitives.ReadInt32LittleEndian(prefix[4..]))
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
            file?.Dispose();
        }
        finally
        {
            lease.Dispose();
        }
    }
}
