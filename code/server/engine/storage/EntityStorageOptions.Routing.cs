using Grpc.Core;

namespace TGame.Server.Engine;

public sealed partial class EntityStorageOptions
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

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
