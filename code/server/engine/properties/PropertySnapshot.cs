using System.Collections.ObjectModel;
using Google.Protobuf;

namespace TGame.Server.Engine;

public sealed class PropertySnapshot
{
    public PropertySnapshot(IReadOnlyDictionary<int, ByteString> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var copy = new Dictionary<int, ByteString>(fields.Count);
        foreach (var (number, bytes) in fields)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            copy.Add(number, ByteString.CopyFrom(bytes.Span));
        }

        Fields = new ReadOnlyDictionary<int, ByteString>(copy);
    }

    public IReadOnlyDictionary<int, ByteString> Fields { get; }
}
