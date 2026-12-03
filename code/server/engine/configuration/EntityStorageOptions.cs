using Grpc.Core;

namespace TGame.Server.Engine;

public sealed class EntityStorageOptions
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;
    private string[] members = [];

    public string[] Members
    {
        get => (string[])members.Clone();
        init => members = value?.Order(StringComparer.Ordinal).ToArray() ?? [];
    }

    public int QueueCapacity { get; init; }
    public string CollectionName { get; init; } = "entity_archives";

    public void Validate()
    {
        if (members.Length == 0 || QueueCapacity <= 0)
        {
            throw new InvalidDataException("Entity storage requires members and a positive queueCapacity.");
        }

        if (string.IsNullOrWhiteSpace(CollectionName) ||
            CollectionName.StartsWith("system.", StringComparison.Ordinal) ||
            CollectionName.Contains('$') ||
            CollectionName.Contains('\0'))
        {
            throw new InvalidDataException("Invalid entity archive collection name.");
        }

        string? previous = null;
        foreach (var name in members)
        {
            if (!ServerProcess.TryParse(name, out var process) || process.Type != ProcessType.DBMgrSvr || name == previous)
            {
                throw new InvalidDataException($"Invalid or repeated entity storage member '{name}'.");
            }

            previous = name;
        }
    }

    public string Select(string id)
    {
        if (!IdText.IsValid(id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid persistent entity ID."));
        }

        // 对规范十进制文本的 ASCII 字节做 FNV-1a，成员按 Ordinal 固定排序。
        ulong hash = FnvOffsetBasis;
        foreach (char digit in id)
        {
            hash = unchecked((hash ^ (byte)digit) * FnvPrime);
        }

        return members[hash % (ulong)members.Length];
    }
}
