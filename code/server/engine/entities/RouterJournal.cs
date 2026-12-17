using System.Buffers.Binary;
using System.Security.Cryptography;
using Google.Protobuf;
using TGame.Transport;

namespace TGame.Server.Engine;

// 文件由快照头、指定数量的快照条目和连续的提交组成。调用方在归属表锁内串行读写。
internal sealed class RouterJournal : IDisposable
{
    private const int MaximumFrameBytes = 1024 * 1024;
    private const int HeaderBytes = 16;
    private const int LengthBytes = 8;
    private readonly string path;
    private readonly FileStream lease;
    private FileStream? file;

    internal RouterJournal(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "ownership.bin");
        lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal long Restore(Action<PeerIdentity, EntityBatch, bool> apply)
    {
        if (!File.Exists(path))
        {
            Checkpoint(0, 0, []);
            return 0;
        }

        file = Open();
        var header = ReadFrame(file);
        if (header is not { Length: HeaderBytes } || !header.AsSpan(0, 4).SequenceEqual("TGR1"u8))
        {
            throw new InvalidDataException("Invalid Router snapshot header.");
        }

        var remaining = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        var operationId = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        if (remaining < 0 || operationId < 0 || (remaining > 0 && operationId == 0))
        {
            throw new InvalidDataException("Invalid Router snapshot position.");
        }

        while (file.Position < file.Length)
        {
            var position = file.Position;
            var data = ReadFrame(file);
            if (data is null)
            {
                if (remaining > 0)
                {
                    throw new InvalidDataException("Incomplete Router snapshot.");
                }

                // 最后一次追加未写完，丢弃残帧后才能继续追加。完整帧校验失败不在此处理。
                file.SetLength(position);
                file.Position = position;
                file.Flush(flushToDisk: true);
                break;
            }

            var commit = RouterCommit.Parser.ParseFrom(data);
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

    internal void Append(RouterCommit commit)
    {
        WriteFrame(file!, commit.ToByteArray());
        file!.Flush(flushToDisk: true);
    }

    internal void Checkpoint(long operationId, int count, IEnumerable<RouterCommit> records)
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

        // 新文件完整落盘后，在同一目录替换旧快照及日志。独占锁跨越替换窗口。
        file?.Dispose();
        File.Move(temp, path, overwrite: true);
        file = Open();
        file.Seek(0, SeekOrigin.End);
    }

    private FileStream Open() => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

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
