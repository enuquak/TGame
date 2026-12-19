using System.Buffers.Binary;
using System.Security.Cryptography;
using Google.Protobuf;
using TGame.Transport;

namespace TGame.Server.Engine;

// 文件由快照头、指定数量的快照条目和连续的提交组成。启动完成后由写入线程串行读写。
internal sealed class RouterJournal : IDisposable
{
    private const int MaximumFrameBytes = 1024 * 1024;
    private const int HeaderBytes = 16;
    private const int LengthBytes = 8;
    private readonly string journalPath;
    private readonly FileStream directoryLock;
    private FileStream? journalFile;
    private long? unconfirmedFrameStart;

    private static ReadOnlySpan<byte> FileSignature => "TGR2"u8;

    internal RouterJournal(string directory)
    {
        Directory.CreateDirectory(directory);
        journalPath = Path.Combine(directory, "ownership.bin");
        directoryLock = new FileStream(journalPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal long Restore(Action<PeerIdentity, ReqBatchChangeRouterEntities, bool> replayEntry, out bool needsUpgrade)
    {
        needsUpgrade = false;
        if (!File.Exists(journalPath))
        {
            WriteSnapshot(0, 0, []);
            return 0;
        }

        journalFile = OpenJournal();
        var header = ReadFrame(journalFile);
        if (header is null || header.Length != HeaderBytes)
        {
            throw new InvalidDataException("Incomplete Router snapshot header.");
        }

        var signature = header.AsSpan(0, FileSignature.Length);
        needsUpgrade = signature.SequenceEqual("TGR1"u8);
        if (!needsUpgrade && !signature.SequenceEqual(FileSignature))
        {
            throw new InvalidDataException("Invalid Router snapshot header.");
        }

        var remainingSnapshotEntities = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        var operationId = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        if (remainingSnapshotEntities < 0 || operationId < 0)
        {
            throw new InvalidDataException("Negative Router snapshot count or position.");
        }

        if (remainingSnapshotEntities > 0 && operationId == 0)
        {
            throw new InvalidDataException("Invalid Router snapshot position.");
        }

        while (journalFile.Position < journalFile.Length)
        {
            var frameStart = journalFile.Position;
            var data = ReadFrame(journalFile);
            if (data is null)
            {
                if (remainingSnapshotEntities > 0)
                {
                    throw new InvalidDataException("Incomplete Router snapshot.");
                }

                // 最后一次追加未写完，丢弃残帧后才能继续追加。完整帧校验失败不在此处理。
                journalFile.SetLength(frameStart);
                journalFile.Position = frameStart;
                journalFile.Flush(flushToDisk: true);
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
                !ServerProcess.TryParse(entry.Process, out var process))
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

            if (needsUpgrade)
            {
                DecodeLegacyChanges(entry.Batch);
            }

            var processIdentity = new PeerIdentity(process, entry.ZkNodeCreationId);
            replayEntry(processIdentity, entry.Batch, isSnapshotEntry);
        }

        if (remainingSnapshotEntities != 0)
        {
            throw new InvalidDataException("Incomplete Router snapshot.");
        }

        return operationId;
    }

    // 只有 TGR1 文件中省略的操作类型表示登记。旧版撤销仍为 1。
    private static void DecodeLegacyChanges(ReqBatchChangeRouterEntities batch)
    {
        foreach (var change in batch.Changes)
        {
            if (change.ChangeType == RouterEntityChangeType.Unspecified)
            {
                change.ChangeType = RouterEntityChangeType.Register;
            }
            else if (change.ChangeType != RouterEntityChangeType.CancelRegister)
            {
                throw new InvalidDataException("Invalid TGR1 Router change type.");
            }
        }
    }

    // 上次刷盘失败时，尾帧可能只写了一部分。再次确认请求前必须回到上次成功的位置。
    internal void DiscardFailedAppend()
    {
        if (unconfirmedFrameStart is not { } frameStart)
        {
            return;
        }

        var output = journalFile!;
        output.SetLength(frameStart);
        output.Position = frameStart;
        output.Flush(flushToDisk: true);
        unconfirmedFrameStart = null;
    }

    internal void AppendAndFlush(RouterJournalEntry entry)
    {
        if (journalFile is null)
        {
            journalFile = OpenJournal();
        }

        var data = entry.ToByteArray();
        unconfirmedFrameStart = journalFile.Seek(0, SeekOrigin.End);
        WriteFrame(journalFile, data);
        journalFile.Flush(flushToDisk: true);
        unconfirmedFrameStart = null;
    }

    internal void WriteSnapshot(long operationId, int count, IEnumerable<RouterJournalEntry> records)
    {
        var temporaryPath = journalPath + ".tmp";
        using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Span<byte> header = stackalloc byte[HeaderBytes];
            FileSignature.CopyTo(header);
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

        // 新文件完整落盘后，在同一目录替换旧快照及日志。独占锁跨越替换窗口。
        // 下次追加时再打开当前文件。替换失败时，原文件仍可继续使用。
        var previousFile = journalFile;
        journalFile = null;
        previousFile?.Dispose();
        File.Move(temporaryPath, journalPath, overwrite: true);
    }

    private FileStream OpenJournal() => new(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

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
            journalFile?.Dispose();
        }
        finally
        {
            directoryLock.Dispose();
        }
    }
}
